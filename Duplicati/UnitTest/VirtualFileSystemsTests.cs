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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Operation;
using Duplicati.Library.Main.Operation.Backup;
using NUnit.Framework;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace Duplicati.UnitTest;

/// <summary>
/// Leaving out the folders where the Linux kernel shows its state as files (#3536)
/// </summary>
public class VirtualFileSystemsTests
{
    /// <summary>
    /// The mount table of an Ubuntu system, shortened from a real one, with a chroot
    /// in /srv/chroot that has its own /proc and /sys
    /// </summary>
    private static readonly string[] Ubuntu =
    [
        "24 29 0:22 / /sys rw,nosuid,nodev,noexec,relatime shared:7 - sysfs sysfs rw",
        "25 29 0:23 / /proc rw,nosuid,nodev,noexec,relatime shared:12 - proc proc rw",
        "26 29 0:5 / /dev rw,nosuid,relatime shared:2 - devtmpfs udev rw,size=8090860k,nr_inodes=2022715,mode=755",
        "27 26 0:24 / /dev/pts rw,nosuid,noexec,relatime shared:3 - devpts devpts rw,gid=5,mode=620,ptmxmode=000",
        "28 29 0:25 / /run rw,nosuid,nodev,noexec,relatime shared:5 - tmpfs tmpfs rw,size=1629412k,mode=755",
        "29 1 8:2 / / rw,relatime shared:1 - ext4 /dev/sda2 rw",
        "30 24 0:6 / /sys/kernel/security rw,nosuid,nodev,noexec,relatime shared:8 - securityfs securityfs rw",
        "31 26 0:26 / /dev/shm rw,nosuid,nodev shared:4 - tmpfs tmpfs rw",
        "32 24 0:27 / /sys/fs/cgroup rw,nosuid,nodev,noexec,relatime shared:9 - cgroup2 cgroup2 rw",
        "33 25 0:28 / /proc/sys/fs/binfmt_misc rw,relatime shared:13 - autofs systemd-1 rw,fd=29",
        "34 29 0:29 / /tmp rw,nosuid,nodev shared:14 - tmpfs tmpfs rw",
        "35 29 8:1 / /boot/efi rw,relatime shared:15 - vfat /dev/sda1 rw",
        "36 29 8:17 / /home rw,relatime shared:16 - ext4 /dev/sdb1 rw",
        "37 29 0:40 / /srv/chroot/proc rw,relatime shared:17 - proc proc rw",
        "38 29 0:41 / /srv/chroot/sys rw,relatime shared:18 - sysfs sysfs rw",
        @"39 36 0:42 / /home/with\040space/proc rw,relatime shared:19 - proc proc rw",
        "40 29 0:43 / /mnt/nas rw,relatime shared:20 - nfs4 nas:/export rw",
    ];

    [Test]
    [Category("Targeted")]
    public void FindsTheFileSystemsOfTheKernel()
        => CollectionAssert.AreEquivalent(
            new[]
            {
                "/sys", "/proc", "/dev", "/dev/pts", "/sys/kernel/security", "/sys/fs/cgroup",
                "/srv/chroot/proc", "/srv/chroot/sys", "/home/with space/proc",
            },
            VirtualFileSystems.Find(Ubuntu).ToList());

    [Test]
    [Category("Targeted")]
    public void KeepsTheFileSystemsThatHoldFiles()
    {
        var found = VirtualFileSystems.Find(Ubuntu).ToList();

        // Files in memory are written by programs and users, and disks and shares hold real files
        foreach (var kept in new[] { "/", "/run", "/tmp", "/dev/shm", "/boot/efi", "/home", "/mnt/nas" })
            Assert.That(found, Does.Not.Contain(kept));
    }

    [Test]
    [Category("Targeted")]
    public void TheLastFileSystemMountedOnAFolderCounts()
    {
        // A disk mounted over a folder hides the file system of the kernel that was there
        var hidden = VirtualFileSystems.Find(
        [
            "25 29 0:23 / /data rw - proc proc rw",
            "41 25 8:33 / /data rw - ext4 /dev/sdc1 rw",
        ]);
        Assert.That(hidden, Is.Empty);

        var shown = VirtualFileSystems.Find(
        [
            "41 29 8:33 / /data rw - ext4 /dev/sdc1 rw",
            "25 41 0:23 / /data rw - proc proc rw",
        ]);
        CollectionAssert.AreEqual(new[] { "/data" }, shown.ToList());
    }

    [Test]
    [Category("Targeted")]
    public void AFileSystemHiddenByOneMountedAboveItIsNotFound()
    {
        // The folder /srv/chroot/proc is now a folder of the disk, which can hold files to back up
        var hidden = VirtualFileSystems.Find(
        [
            "29 1 8:2 / / rw - ext4 /dev/sda2 rw",
            "25 29 0:23 / /proc rw - proc proc rw",
            "37 29 0:40 / /srv/chroot/proc rw - proc proc rw",
            "50 29 8:33 / /srv/chroot rw - ext4 /dev/sdc1 rw",
        ]);
        CollectionAssert.AreEqual(new[] { "/proc" }, hidden.ToList());

        // Mounted inside the disk, it is in use
        var shown = VirtualFileSystems.Find(
        [
            "29 1 8:2 / / rw - ext4 /dev/sda2 rw",
            "50 29 8:33 / /srv/chroot rw - ext4 /dev/sdc1 rw",
            "37 50 0:40 / /srv/chroot/proc rw - proc proc rw",
            // A folder whose name only starts in the same way is not above it
            "51 29 8:34 / /srv/chroot/pro rw - ext4 /dev/sdd1 rw",
        ]);
        CollectionAssert.AreEqual(new[] { "/srv/chroot/proc" }, shown.ToList());
    }

    [Test]
    [Category("Targeted")]
    public void AMountTableWithALoopIsRead()
        => Assert.That(
            VirtualFileSystems.Find(
            [
                "1 9 0:23 / /proc rw - proc proc rw",
                "2 1 0:24 / /proc rw - proc proc rw",
                "1 2 0:25 / /proc rw - proc proc rw",
            ]).ToList(),
            Is.Not.Null);

    [Test]
    [Category("Targeted")]
    public void LinesThatCannotBeReadAreSkipped()
        => CollectionAssert.AreEqual(
            new[] { "/proc" },
            VirtualFileSystems.Find(["", "not a mount line", "25 29 0:23 / /proc rw - proc proc rw"]).ToList());

    [Test]
    [Category("Targeted")]
    public void OnlyTheOutermostFoldersAreReported()
        => CollectionAssert.AreEquivalent(
            new[] { "/sys/", "/proc/", "/dev/", "/srv/chroot/proc/", "/system/" },
            VirtualFileSystems.Outermost(
            [
                "/sys/", "/sys/kernel/security/", "/sys/fs/cgroup/", "/proc/", "/dev/", "/dev/pts/",
                "/srv/chroot/proc/", "/proc/",
                // A folder whose name only starts in the same way is not inside
                "/system/",
            ]).ToList());

    [Test]
    [Category("Targeted")]
    [Platform("Linux")]
    public void ABackupOfTheRootLeavesOutProcAndSys()
    {
        var paths = BackupHandler.GetBlacklistedPaths(Options(), ["/"]);

        // Without the separator at the end, the folder is kept and what is in it is left out
        Assert.That(paths, Does.Contain("/proc"));
        Assert.That(paths, Does.Contain("/sys"));
        Assert.That(paths, Does.Not.Contain("/proc/"));
        // The folders inside are left out with the outer folder
        Assert.That(paths.Where(p => p.StartsWith("/proc/", StringComparison.Ordinal)), Is.Empty);
    }

    [Test]
    [Category("Targeted")]
    [Platform("Linux")]
    public void AFolderChosenAsSourceIsKept()
    {
        // A source is a choice of the user, so it is not left out
        Assert.That(BackupHandler.GetBlacklistedPaths(Options(), ["/proc/"]), Does.Not.Contain("/proc"));

        // Also when another source is above it
        var both = BackupHandler.GetBlacklistedPaths(Options(), ["/", "/proc/"]);
        Assert.That(both, Does.Not.Contain("/proc"));
        Assert.That(both, Does.Contain("/sys"));

        // A source next to the folders is not affected by them
        var paths = BackupHandler.GetBlacklistedPaths(Options(), ["/etc/"]);
        Assert.That(paths.Where(p => p.StartsWith("/proc", StringComparison.Ordinal) || p.StartsWith("/sys", StringComparison.Ordinal)), Is.Empty);
    }

    [Test]
    [Category("Targeted")]
    [Platform("Linux")]
    public void TheFoldersAreKeptWhenAskedFor()
    {
        var options = new Options(new Dictionary<string, string?>
        {
            ["dbpath"] = "/tmp/duplicati-virtual-file-systems-test.sqlite",
            ["include-kernel-file-systems"] = "true",
        });

        var paths = BackupHandler.GetBlacklistedPaths(options, ["/"]);
        Assert.That(paths.Where(p => p.StartsWith("/proc", StringComparison.Ordinal) || p.StartsWith("/sys", StringComparison.Ordinal)), Is.Empty);
    }

    [Test]
    [Category("Targeted")]
    public async Task AFolderWithBlacklistedContentsIsStoredEmptyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "duplicati-virtual-file-systems-" + Guid.NewGuid().ToString("N"));
        var sep = Path.DirectorySeparatorChar;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "kernel", "sub"));
            Directory.CreateDirectory(Path.Combine(root, "data"));
            File.WriteAllText(Path.Combine(root, "kernel", "state"), "1");
            File.WriteAllText(Path.Combine(root, "kernel", "sub", "inner"), "1");
            File.WriteAllText(Path.Combine(root, "data", "file"), "1");

            // As a restored system needs the folder to mount on, only what is in it is left out
            var blacklist = new HashSet<string>(Library.Utility.Utility.ClientFilenameStringComparer) { Path.Combine(root, "kernel") };

            var found = await EnumerateAsync([root + sep], blacklist);
            Assert.That(found, Does.Contain(Path.Combine(root, "kernel") + sep));
            Assert.That(found, Does.Contain(Path.Combine(root, "data", "file")));
            Assert.That(found.Where(p => p.StartsWith(Path.Combine(root, "kernel") + sep, StringComparison.Ordinal) && p.Length > root.Length + "/kernel/".Length), Is.Empty);

            // A source inside the folder is a choice of the user, and is read
            var chosen = await EnumerateAsync([Path.Combine(root, "kernel", "sub") + sep], blacklist);
            Assert.That(chosen, Does.Contain(Path.Combine(root, "kernel", "sub", "inner")));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static async Task<List<string>> EnumerateAsync(string[] sources, HashSet<string> blacklist)
    {
        var options = Options();
        using var provider = await BackupHandler.GetSourceProviderAsync(sources, options, CancellationToken.None);

        var result = new List<string>();
        await foreach (var entry in FileEnumerationProcess.EnumerateAsync(
            provider, null, default, new Library.Utility.FilterExpression(), options.SymlinkPolicy, options.HardlinkPolicy,
            true, false, null, null, null, blacklist, null, null, CancellationToken.None))
            result.Add(entry.Path);

        return result;
    }

    [Test]
    [Category("Targeted")]
    [Platform(Exclude = "Linux")]
    public void NothingIsFoundOnOtherSystems()
        => Assert.That(VirtualFileSystems.List(), Is.Empty);

    private static Options Options()
        => new(new Dictionary<string, string?> { ["dbpath"] = "/tmp/duplicati-virtual-file-systems-test.sqlite" });
}
