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
using Duplicati.Library.Main.Operation.Backup;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Finding the container's own files among the files of the host (#5992)
/// </summary>
public class ContainerOwnFoldersTests
{
    private const string SNAPSHOTS = "/var/lib/desktop-containerd/daemon/io.containerd.snapshotter.v1.overlayfs/snapshots";
    private const string CONTAINER_ID = "bf774455b8a1f02e1509f561f1c4bb47d624e26a0e4e6631e74632e4901de793";

    /// <summary>
    /// The mount table of a container started with -v /:/source on Docker Desktop
    /// (containerd snapshotter), shortened from a real one
    /// </summary>
    private static readonly string[] DockerDesktop =
    [
        $"94 62 0:43 / / rw,relatime master:30 - overlay overlay rw,lowerdir={SNAPSHOTS}/10967/fs:{SNAPSHOTS}/1/fs,upperdir={SNAPSHOTS}/10968/fs,workdir={SNAPSHOTS}/10968/work",
        "95 94 0:26 / /proc rw,nosuid,nodev,noexec,relatime - proc proc rw",
        "100 94 0:23 / /source rw,relatime - overlay overlay rw,lowerdir=/lower,upperdir=/upper,workdir=/work",
        "101 100 254:16 / /source/oldroot rw,relatime - ext4 /dev/root rw",
        "102 100 0:28 / /source/var rw,nosuid,nodev - tmpfs tmpfs rw",
        "103 102 254:1 / /source/var/lib rw,relatime - ext4 /dev/vda1 rw",
        "104 103 254:1 /docker /source/var/lib/docker rw,relatime - ext4 /dev/vda1 rw",
        $"105 104 0:43 / /source/var/lib/docker/rootfs/overlayfs/{CONTAINER_ID} rw,relatime - overlay overlay rw,lowerdir=/x,upperdir=/y,workdir=/z",
    ];

    /// <summary>
    /// The mount table of a container started with -v /:/hostfs on Linux (overlay2 driver)
    /// </summary>
    private static readonly string[] Overlay2 =
    [
        "500 400 0:52 / / rw,relatime - overlay overlay rw,lowerdir=/var/lib/docker/overlay2/l/ABC:/var/lib/docker/overlay2/l/DEF,upperdir=/var/lib/docker/overlay2/4f1c/diff,workdir=/var/lib/docker/overlay2/4f1c/work,nouserxattr",
        "501 500 0:55 / /proc rw,nosuid,nodev,noexec,relatime - proc proc rw",
        "510 500 8:1 / /hostfs rw,relatime - ext4 /dev/sda1 rw",
        "511 510 0:52 / /hostfs/var/lib/docker/overlay2/4f1c/merged rw,relatime - overlay overlay rw,lowerdir=/x,upperdir=/y,workdir=/z",
        "520 500 8:1 /var/lib/docker /dockerdata rw,relatime - ext4 /dev/sda1 rw",
        "530 500 8:17 /backups /data rw,relatime - ext4 /dev/sdb1 rw",
    ];

    private static List<string> Find(string[] lines, params string[] existingFolders)
        => ContainerOwnFolders.Find(lines, existingFolders.Contains).ToList();

    [Test]
    [Category("Targeted")]
    public void FindsTheOwnFoldersOnDockerDesktop()
    {
        var folders = Find(DockerDesktop, "/source" + SNAPSHOTS + "/10968");

        Assert.That(folders, Is.EquivalentTo(new[]
        {
            $"/source/var/lib/docker/rootfs/overlayfs/{CONTAINER_ID}/",
            "/source" + SNAPSHOTS + "/10968/",
        }));
    }

    [Test]
    [Category("Targeted")]
    public void FindsTheOwnFoldersWithTheOverlay2Driver()
    {
        var folders = Find(Overlay2, "/hostfs/var/lib/docker/overlay2/4f1c", "/dockerdata/overlay2/4f1c");

        Assert.That(folders, Is.EquivalentTo(new[]
        {
            "/hostfs/var/lib/docker/overlay2/4f1c/merged/",
            "/hostfs/var/lib/docker/overlay2/4f1c/",
            // A folder of the host mounted on its own
            "/dockerdata/overlay2/4f1c/",
        }));
    }

    [Test]
    [Category("Targeted")]
    public void AFolderThatIsNotThereIsNotReturned()
    {
        // Only the own root file system, which is found from the mount table alone
        Assert.That(Find(Overlay2), Is.EqualTo(new[] { "/hostfs/var/lib/docker/overlay2/4f1c/merged/" }));
    }

    [Test]
    [Category("Targeted")]
    public void NothingIsFoundOutsideAContainer()
    {
        string[] host =
        [
            "22 1 8:1 / / rw,relatime shared:1 - ext4 /dev/sda1 rw",
            "23 22 0:21 / /proc rw,nosuid,nodev,noexec,relatime shared:12 - proc proc rw",
            "24 22 8:1 / /mnt/again rw,relatime shared:1 - ext4 /dev/sda1 rw",
        ];

        Assert.That(Find(host, "/mnt/again/anything"), Is.Empty);
    }

    [Test]
    [Category("Targeted")]
    public void TheWritableLayerAndWorkFolderAreLeftOutOnTheirOwnWhenApart()
    {
        string[] lines =
        [
            "1 0 0:40 / / rw - overlay overlay rw,lowerdir=/l,upperdir=/store/upper/c1,workdir=/scratch/work/c1",
            "2 1 8:1 / /host rw - ext4 /dev/sda1 rw",
        ];

        var folders = Find(lines, "/host/store/upper/c1", "/host/scratch/work/c1");

        Assert.That(folders, Is.EquivalentTo(new[] { "/host/store/upper/c1/", "/host/scratch/work/c1/" }));
    }

    [Test]
    [Category("Targeted")]
    public void EscapedCharactersInTheMountTableAreDecoded()
    {
        var entry = ContainerOwnFolders.ParseLine(@"36 35 98:0 /a\040b /mnt/with\040space\134x rw,noatime master:1 shared:2 - ext4 /dev/root rw,errors=continue");

        Assert.That(entry, Is.Not.Null);
        Assert.That(entry!.Device, Is.EqualTo("98:0"));
        Assert.That(entry.Root, Is.EqualTo("/a b"));
        Assert.That(entry.MountPoint, Is.EqualTo(@"/mnt/with space\x"));
        Assert.That(entry.FileSystemType, Is.EqualTo("ext4"));
        Assert.That(entry.SuperOptions, Is.EqualTo("rw,errors=continue"));
    }

    [Test]
    [Category("Targeted")]
    public void ALineWithoutTheSeparatorIsSkipped()
        => Assert.That(ContainerOwnFolders.ParseLine("36 35 98:0 / /mnt rw"), Is.Null);
}
