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
/// When none of the files of a backup are listed, the destination is more likely to be wrong than
/// the files are to be lost, so the messages must not lead to removing data. Suggested in issue #8518.
/// </summary>
[TestFixture]
public class NoRemoteFilesFoundMessageTests : BasicSetupHelper
{
    private string Target => "file://" + TARGETFOLDER;

    private async Task MakeBackupAsync()
    {
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "a"), RandomNumberGenerator.GetBytes(100 * 1024));
        using var c = new Controller(Target, TestOptions, null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    private void RemoveRemoteFiles(string pattern)
    {
        foreach (var file in Directory.GetFiles(TARGETFOLDER, pattern))
            File.Delete(file);
    }

    [Test]
    [Category("Targeted")]
    public async Task BackupAsksToCheckTheDestinationWhenNoFilesAreFound()
    {
        await MakeBackupAsync();
        RemoveRemoteFiles("*");

        using var c = new Controller(Target, TestOptions, null);
        var error = Assert.CatchAsync<RemoteListVerificationException>(async () => await c.BackupAsync([DATAFOLDER]));
        Assert.That(error!.HelpID, Is.EqualTo("MissingRemoteFiles"));
        Assert.That(error.Message, Does.Contain("Check that the destination"));
        // The user interface shows a repair button for this text
        Assert.That(error.Message, Does.Not.Contain("please run repair"));
    }

    [Test]
    [Category("Targeted")]
    public async Task BackupStillPointsToRepairWhenSomeFilesAreFound()
    {
        await MakeBackupAsync();
        RemoveRemoteFiles("*.dindex.*");

        using var c = new Controller(Target, TestOptions, null);
        var error = Assert.CatchAsync<RemoteListVerificationException>(async () => await c.BackupAsync([DATAFOLDER]));
        Assert.That(error!.Message, Does.Contain("please run repair"));
    }

    [TestCase("*")]
    [TestCase("*.dblock.*")]
    [Category("Targeted")]
    public async Task RepairDoesNotSuggestPurgingWhenNoDataFilesAreFound(string removed)
    {
        await MakeBackupAsync();
        RemoveRemoteFiles(removed);

        using var c = new Controller(Target, TestOptions, null);
        var error = Assert.CatchAsync<UserInformationException>(async () => await c.RepairAsync());
        Assert.That(error!.HelpID, Is.EqualTo("MissingDblockFiles"));
        Assert.That(error.Message, Does.Contain("Check that the destination"));
        Assert.That(error.Message, Does.Not.Contain("purge-broken-files"));
    }

    [Test]
    [Category("Targeted")]
    public async Task RepairStillSuggestsPurgingWhenSomeDataFilesAreFound()
    {
        await MakeBackupAsync();
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "b"), RandomNumberGenerator.GetBytes(100 * 1024));
        using (var c = new Controller(Target, TestOptions, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        File.Delete(Directory.GetFiles(TARGETFOLDER, "*.dblock.*").First());

        using var c2 = new Controller(Target, TestOptions, null);
        var error = Assert.CatchAsync<UserInformationException>(async () => await c2.RepairAsync());
        Assert.That(error!.Message, Does.Contain("purge-broken-files"));
    }
}
