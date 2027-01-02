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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Operation.Sync;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// With several sources, each one is synchronized to a folder named after its last folder,
/// so two sources can end up in the same folder on the destination
/// </summary>
[TestFixture]
[Category("Sync")]
public class SyncSharedSourceFolderTests : BasicSetupHelper
{
    private string target = null!;

    [SetUp]
    public void SetUpTarget()
    {
        target = Path.Combine(BASEFOLDER, "sync-target");
        if (Directory.Exists(target))
            Directory.Delete(target, true);
        Directory.CreateDirectory(target);
    }

    private string CreateSource(string parent, string file)
    {
        var dir = Path.Combine(DATAFOLDER, parent, "Documents");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, file), parent);
        return dir;
    }

    private async Task<ISyncResults> SyncAsync(string[] sources, bool delete, bool snapshots = false, string stateMode = "UseRemoteState")
    {
        using var c = new Controller("file://" + target.Replace('\\', '/'), new Dictionary<string, string?>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = delete ? "true" : "false",
            [Options.SYNC_SNAPSHOT_FOLDERS_OPTION] = snapshots ? "true" : "false",
            ["sync-remote-state"] = stateMode,
        }, null);
        return await c.SyncAsync(sources, null);
    }

    [Test]
    public async Task ADeleteWithASharedFolderIsRefusedAsync()
    {
        var sources = new[] { CreateSource("alice", "a.txt"), CreateSource("bob", "b.txt") };

        await SyncAsync(sources, false);
        var ex = Assert.ThrowsAsync<UserInformationException>(() => SyncAsync(sources, true));

        Assert.That(ex!.HelpID, Is.EqualTo("SyncSourcesShareFolder"));
        Assert.That(Directory.GetFiles(Path.Combine(target, "Documents")).Select(Path.GetFileName), Is.EquivalentTo(new[] { "a.txt", "b.txt" }));
    }

    [Test]
    [TestCase(false, false, "UseRemoteState")]
    // A snapshot folder starts empty, so nothing is deleted from it
    [TestCase(true, true, "UseRemoteState")]
    // The destination is not listed, so nothing is deleted from it
    [TestCase(true, false, "BlindlyUpload")]
    public async Task ASharedFolderIsWarnedAboutWithoutADeleteAsync(bool delete, bool snapshots, string stateMode)
    {
        var res = await SyncAsync([CreateSource("alice", "a.txt"), CreateSource("bob", "b.txt")], delete, snapshots, stateMode);

        Assert.That(res.Errors, Is.Empty);
        Assert.That(res.Warnings.Count(x => x.Contains("SyncSourcesShareFolder")), Is.EqualTo(1));
        Assert.That(res.FilesUploaded, Is.EqualTo(2));
    }

    [Test]
    [TestCase(new[] { "/a/docs/" }, false, false)]
    [TestCase(new[] { "/a/docs/", "/b/photos/" }, false, false)]
    [TestCase(new[] { "/a/docs/", "/a/docs/" }, false, false)]
    [TestCase(new[] { "/a/docs/", "/a/docs" }, false, false)]
    [TestCase(new[] { "/a/docs/", "/a/docs", "/b/docs" }, false, true)]
    [TestCase(new[] { "/a/docs/", "/b/docs/" }, false, true)]
    [TestCase(new[] { "/a/docs/", "/b/Docs/" }, false, false)]
    [TestCase(new[] { "/a/docs/", "/b/Docs/" }, true, true)]
    // A source without a name is synchronized to the destination root, next to the other folder
    [TestCase(new[] { "/", "/b/docs/" }, false, true)]
    [TestCase(new[] { "@/mnt/docs|ftp://host/x", "/b/docs/" }, false, true)]
    public void SharedFoldersAreFound(string[] sources, bool ignoreCase, bool isShared)
    {
        void Check() => SyncHandler.CheckSourceFolderNames(sources, ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal, true);

        if (isShared)
            Assert.Throws<UserInformationException>(Check);
        else
            Assert.DoesNotThrow(Check);
    }

    [Test]
    public void OnlyTheSourcesThatShareAFolderAreNamed()
    {
        var ex = Assert.Throws<UserInformationException>(() => SyncHandler.CheckSourceFolderNames(
            ["/a/docs/", "/b/docs/", "/c/photos/"], StringComparer.Ordinal, true));
        Assert.That(ex!.Message, Does.Contain("/a/docs/, /b/docs/").And.Not.Contain("photos"));
    }

    [Test]
    public void TheCredentialsOfARemoteSourceAreNotShown()
    {
        var ex = Assert.Throws<UserInformationException>(() => SyncHandler.CheckSourceFolderNames(
            ["@/mnt/docs|ftp://host/x?auth-username=user&auth-password=secret", "/b/docs/"], StringComparer.Ordinal, true));
        Assert.That(ex!.Message, Does.Not.Contain("secret"));
    }
}
