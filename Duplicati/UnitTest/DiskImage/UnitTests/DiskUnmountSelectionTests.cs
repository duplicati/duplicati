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
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.Versioning;
using WindowsDisk = Duplicati.Library.SourceProvider.DiskImage.Disk.Windows;
using LinuxDisk = Duplicati.Library.SourceProvider.DiskImage.Disk.Linux;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace Duplicati.UnitTest.DiskImage.UnitTests;

[TestFixture]
[Category("DiskImageUnit")]
public class DiskUnmountSelectionTests
{
    [TestCase(@"\\.\PhysicalDrive0", 0)]
    [TestCase(@"\\.\PhysicalDrive10", 10)]
    [TestCase(@"\\.\PhysicalDrive101", 101)]
    [TestCase(@"\\.\PHYSICALDRIVE42\", 42)]
    [SupportedOSPlatform("windows")]
    public void Windows_TryParsePhysicalDriveNumber_ParsesFullMultiDigitNumber(string path, int expected)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows disk parser test.");
            return;
        }

        Assert.IsTrue(WindowsDisk.TryParsePhysicalDriveNumber(path, out var actual));
        Assert.AreEqual(expected, actual);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(@"\\.\PhysicalDrive")]
    [TestCase(@"\\.\PhysicalDrive-1")]
    [TestCase(@"\\.\PhysicalDrive+1")]
    [TestCase(@"\\.\PhysicalDrive10a")]
    [TestCase(@"\\.\PhysicalDrive10\extra")]
    [TestCase(@"\\.\Volume{1234}")]
    [TestCase(@"C:\disk10")]
    [SupportedOSPlatform("windows")]
    public void Windows_TryParsePhysicalDriveNumber_RejectsInvalidDeviceNames(string? path)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows disk parser test.");
            return;
        }

        Assert.IsFalse(WindowsDisk.TryParsePhysicalDriveNumber(path, out _));
    }

    [Test]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Tests inject all sysfs and path resolution delegates and run on all platforms.")]
    public void Linux_FindMountedPartitions_DoesNotMatchPrefixCollidingDisks()
    {
        var mounts = new[]
        {
            "/dev/sda1 /boot ext4 rw 0 0",
            "/dev/sda2 / ext4 rw 0 0",
            "/dev/sdaa1 /mnt/other ext4 rw 0 0",
            "/dev/nvme0n1p1 /mnt/nvme1 ext4 rw 0 0",
            "/dev/nvme0n10p1 /mnt/nvme10 ext4 rw 0 0",
            "/dev/disk/by-uuid/abc-123 /mnt/byuuid ext4 rw 0 0",
            "tmpfs /tmp tmpfs rw 0 0"
        };

        var symlinks = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/dev/disk/by-uuid/abc-123"] = "/dev/sda3"
        };

        var sysfsParents = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sda1"] = "sda",
            ["sda2"] = "sda",
            ["sda3"] = "sda",
            ["sdaa1"] = "sdaa",
            ["nvme0n1p1"] = "nvme0n1",
            ["nvme0n10p1"] = "nvme0n10"
        };

        var knownDisks = new HashSet<string>(StringComparer.Ordinal) { "sda", "sdaa", "nvme0n1", "nvme0n10" };

        string Resolve(string p) => symlinks.TryGetValue(p, out var target) ? target : p;
        string? Parent(string name) => sysfsParents.TryGetValue(name, out var parent) ? parent : null;
        bool Exists(string name) => knownDisks.Contains(name);

        var sdaMounts = LinuxDisk.FindMountedPartitions("/dev/sda", mounts, Resolve, Parent, Exists);
        CollectionAssert.AreEquivalent(new[] { "/dev/sda1", "/dev/sda2", "/dev/disk/by-uuid/abc-123" }, sdaMounts);

        var nvme1Mounts = LinuxDisk.FindMountedPartitions("/dev/nvme0n1", mounts, Resolve, Parent, Exists);
        CollectionAssert.AreEquivalent(new[] { "/dev/nvme0n1p1" }, nvme1Mounts);

        var nvme10Mounts = LinuxDisk.FindMountedPartitions("/dev/nvme0n10", mounts, Resolve, Parent, Exists);
        CollectionAssert.AreEquivalent(new[] { "/dev/nvme0n10p1" }, nvme10Mounts);
    }

    [Test]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Tests inject all sysfs and path resolution delegates and run on all platforms.")]
    public void Linux_FindMountedPartitions_ThrowsWhenTargetBlockDeviceCannotBeResolvedInSysfs()
    {
        var mounts = new[] { "/dev/sda1 /boot ext4 rw 0 0" };
        Assert.Throws<InvalidDataException>(() =>
            LinuxDisk.FindMountedPartitions(
                "/dev/unknown0",
                mounts,
                p => p,
                _ => null,
                _ => false));

        Assert.Throws<InvalidDataException>(() =>
            LinuxDisk.FindMountedPartitions(
                "/tmp/not-a-dev-node",
                mounts,
                p => p,
                _ => null,
                _ => true));
    }

    [Test]
    [SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "Tests inject all sysfs and path resolution delegates and run on all platforms.")]
    public void Linux_FindMountedPartitions_MatchesPartitionTargetWithoutMatchingPrefixCollisions()
    {
        var mounts = new[]
        {
            "/dev/sda1 /boot ext4 rw 0 0",
            "/dev/sda2 / ext4 rw 0 0",
            "/dev/sda10 /mnt/p10 ext4 rw 0 0",
            "/dev/sdaa1 /mnt/other ext4 rw 0 0",
            "/dev/disk/by-uuid/p1-uuid /mnt/p1-link ext4 rw 0 0",
            "/dev/loop1p1 /mnt/loop1p1 ext4 rw 0 0",
            "/dev/loop1p10 /mnt/loop1p10 ext4 rw 0 0",
            "/dev/loop10p1 /mnt/loop10p1 ext4 rw 0 0"
        };

        var symlinks = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["/dev/disk/by-uuid/p1-uuid"] = "/dev/sda1"
        };

        var sysfsParents = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sda1"] = "sda",
            ["sda2"] = "sda",
            ["sda10"] = "sda",
            ["sdaa1"] = "sdaa",
            ["loop1p1"] = "loop1",
            ["loop1p10"] = "loop1",
            ["loop10p1"] = "loop10"
        };

        // Models /sys/class/block containing both whole disks and partitions
        var knownBlockDevices = new HashSet<string>(StringComparer.Ordinal)
        {
            "sda", "sda1", "sda2", "sda10", "sdaa", "sdaa1",
            "loop1", "loop1p1", "loop1p10", "loop10", "loop10p1"
        };

        string Resolve(string p) => symlinks.TryGetValue(p, out var target) ? target : p;
        string? Parent(string name) => sysfsParents.TryGetValue(name, out var parent) ? parent : null;
        bool Exists(string name) => knownBlockDevices.Contains(name);

        var sda1Mounts = LinuxDisk.FindMountedPartitions("/dev/sda1", mounts, Resolve, Parent, Exists);
        CollectionAssert.AreEquivalent(new[] { "/dev/sda1", "/dev/disk/by-uuid/p1-uuid" }, sda1Mounts);

        var loop1p1Mounts = LinuxDisk.FindMountedPartitions("/dev/loop1p1", mounts, Resolve, Parent, Exists);
        CollectionAssert.AreEquivalent(new[] { "/dev/loop1p1" }, loop1p1Mounts);
    }
}
