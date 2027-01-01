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
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A folder in the source that cannot be read must not stop a sync, and what the destination
/// has of it must be kept
/// </summary>
[Category("Sync")]
public class SyncUnreadableFolderTests : BasicSetupHelper
{
    private string Source => Path.Combine(DATAFOLDER, "source");
    private string Locked => Path.Combine(Source, "locked");

    [Test]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task TheOtherFoldersAreSynchronizedAsync(bool delete, bool excludeEmptyFolders)
    {
        foreach (var folder in new[] { "a", "locked", "z" })
        {
            Directory.CreateDirectory(Path.Combine(Source, folder));
            File.WriteAllText(Path.Combine(Source, folder, "old.txt"), folder);
        }

        var first = await SyncAsync(delete, excludeEmptyFolders);
        Assert.That(first.Warnings, Is.Empty);
        Assert.That(first.Errors, Is.Empty);

        foreach (var folder in new[] { "a", "z" })
        {
            File.Delete(Path.Combine(Source, folder, "old.txt"));
            File.WriteAllText(Path.Combine(Source, folder, "new.txt"), folder);
        }

        using (Unlistable(Locked))
        {
            if (CanList(Locked))
                Assert.Ignore("The permissions do not apply to this user");

            var second = await SyncAsync(delete, excludeEmptyFolders);
            Assert.That(second.Errors, Is.Empty);
            // On macOS the extended attributes of the folder cannot be read either, which gives warnings from the filter
            Assert.That(second.Warnings, Has.All.Contain(Locked));
            Assert.That(second.Warnings.Count(x => x.Contains("SyncHandler-PermissionDenied")), Is.EqualTo(1));
        }

        var expected = new List<string> { "a/new.txt", "locked/old.txt", "z/new.txt" };
        if (!delete)
            expected.AddRange(["a/old.txt", "z/old.txt"]);
        Assert.That(
            Directory.GetFiles(TARGETFOLDER, "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(TARGETFOLDER, x).Replace('\\', '/')),
            Is.EquivalentTo(expected));
    }

    /// <summary>
    /// A snapshot without the files of the folder must not replace one that has them
    /// </summary>
    [Test]
    public async Task TheOlderSnapshotIsKeptAsync()
    {
        Directory.CreateDirectory(Locked);
        File.WriteAllText(Path.Combine(Locked, "old.txt"), "locked");
        File.WriteAllText(Path.Combine(Source, "a.txt"), "a");

        (string, string)[] snapshots = [(Options.SYNC_SNAPSHOT_FOLDERS_OPTION, "true"), (Options.SYNC_KEEP_SNAPSHOTS_OPTION, "1")];
        Assert.That((await SyncAsync(false, false, snapshots)).Warnings, Is.Empty);
        await Task.Delay(1100);

        using (Unlistable(Locked))
        {
            if (CanList(Locked))
                Assert.Ignore("The permissions do not apply to this user");

            var second = await SyncAsync(false, false, snapshots);
            Assert.That(second.Warnings.Count(x => x.Contains("SnapshotRetentionSkipped")), Is.EqualTo(1));
        }
        Assert.That(Directory.GetFiles(TARGETFOLDER, "a.txt", SearchOption.AllDirectories), Has.Length.EqualTo(2));
        Assert.That(Directory.GetFiles(TARGETFOLDER, "old.txt", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        await Task.Delay(1100);

        // The next complete run removes the older snapshots
        Assert.That((await SyncAsync(false, false, snapshots)).Warnings, Is.Empty);
        Assert.That(Directory.GetFiles(TARGETFOLDER, "a.txt", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        Assert.That(Directory.GetFiles(TARGETFOLDER, "old.txt", SearchOption.AllDirectories), Has.Length.EqualTo(1));
    }

    private async Task<ISyncResults> SyncAsync(bool delete, bool excludeEmptyFolders, params (string Key, string Value)[] extra)
    {
        var options = new Dictionary<string, string?>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["sync-then-delete"] = delete ? "true" : "false",
            ["exclude-empty-folders"] = excludeEmptyFolders ? "true" : "false",
        };
        foreach (var (key, value) in extra)
            options[key] = value;
        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        return await c.SyncAsync([Source], null);
    }

    private static bool CanList(string path)
    {
        try
        {
            Directory.GetFileSystemEntries(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    /// <summary>
    /// Makes a folder impossible to list until disposed, while the folder itself can still be read
    /// </summary>
    private static IDisposable Unlistable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(path);
            var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
            var security = info.GetAccessControl();
            security.AddAccessRule(rule);
            info.SetAccessControl(security);
            return new Restore(() =>
            {
                if (!OperatingSystem.IsWindows())
                    return;
                var s = info.GetAccessControl();
                s.RemoveAccessRule(rule);
                info.SetAccessControl(s);
            });
        }

        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.UserExecute);
        return new Restore(() =>
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, mode);
        });
    }
}
