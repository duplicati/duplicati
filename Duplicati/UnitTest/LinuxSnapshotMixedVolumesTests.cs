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
using System.Runtime.Versioning;
using Duplicati.Library.Logging;
using Duplicati.Library.Snapshots;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// A source that is not on an LVM volume, such as /boot, made the whole snapshot fail, so a backup
/// with a required snapshot could not include it. The real LVM scripts run here with stand-ins for
/// the LVM tools on the path: the folder "volume" is on an LVM volume, and the rest is not.
/// </summary>
[TestFixture]
[SupportedOSPlatform("linux")]
public class LinuxSnapshotMixedVolumesTests
{
    private string m_folder = null!;
    private string m_volume = null!;
    private string m_plain = null!;
    private string? m_oldPath;

    [SetUp]
    public void SetUp()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("The LVM scripts run on Linux");

        m_folder = Path.Combine(Path.GetTempPath(), "lvm-snapshot-test-" + Guid.NewGuid().ToString("N"));
        m_volume = Path.Combine(m_folder, "volume");
        m_plain = Path.Combine(m_folder, "plain");
        Directory.CreateDirectory(Path.Combine(m_folder, "bin"));
        Directory.CreateDirectory(Path.Combine(m_volume, "data"));
        Directory.CreateDirectory(m_plain);
        File.WriteAllText(Path.Combine(m_volume, "data", "a.txt"), "on lvm");
        File.WriteAllText(Path.Combine(m_plain, "b.txt"), "not on lvm");
        File.WriteAllText(Path.Combine(m_folder, "snapshot-device"), "");

        WriteCommand("df", $@"path=""${{@: -1}}""
if [ ""$1"" == ""-PT"" ]; then printf 'Filesystem Type 1024-blocks Used Available Capacity Mounted on\n/dev/mapper/vg0-lv0 ext4 100 1 99 1%% {m_volume}\n'; exit 0; fi
echo 'Filesystem 1024-blocks Used Available Capacity Mounted on'
case ""$path"" in
  {m_volume}*) echo ""/dev/mapper/vg0-lv0 100 1 99 1% {m_volume}"";;
  */duplicati-*) echo ""/dev/mapper/vg0-snap 100 1 99 1% $path"";;
  *) echo ""/dev/sda1 100 1 99 1% {m_folder}"";;
esac");
        WriteCommand("lvs", @"case ""$*"" in
  *vg_free_count*) echo '  100';;
  *vg_name,lv_name*) case ""$1"" in *vg0-lv0) echo '  vg0 lv0';; *vg0-snap) echo '  vg0 snap';; esac;;
  *vg_name*) echo '  vg0';;
  *origin*) echo '  lv0';;
esac");
        WriteCommand("lvcreate", "exit 0");
        WriteCommand("lvdisplay", $"echo '  LV Path                {m_folder}/snapshot-device'");
        // The stand-in for a snapshot is a copy of the volume, made when it is mounted
        WriteCommand("mount", $@"if [ ""$#"" -eq 0 ]; then exit 0; fi
cp -a ""{m_volume}/."" ""${{@: -1}}/""");
        WriteCommand("umount", @"find ""${@: -1}"" -mindepth 1 -delete");
        WriteCommand("lvremove", $"touch '{m_folder}/lvremove-was-called'");

        m_oldPath = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", Path.Combine(m_folder, "bin") + ":" + m_oldPath);
    }

    [TearDown]
    public void TearDown()
    {
        if (m_oldPath != null)
            Environment.SetEnvironmentVariable("PATH", m_oldPath);
        if (m_folder != null && Directory.Exists(m_folder))
            Directory.Delete(m_folder, true);
    }

    private void WriteCommand(string name, string body)
    {
        var path = Path.Combine(m_folder, "bin", name);
        File.WriteAllText(path, "#!/bin/bash\n" + body.Replace("\r\n", "\n") + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static string Read(LinuxSnapshot snapshot, string path)
    {
        using var reader = new StreamReader(snapshot.OpenRead(path));
        return reader.ReadToEnd();
    }

    [Test]
    public void ASourceThatIsNotOnLvmIsReadWithoutASnapshot()
    {
        var onLvm = Path.Combine(m_volume, "data", "a.txt");
        var notOnLvm = Path.Combine(m_plain, "b.txt");
        var warnings = new List<LogEntry>();

        using (Log.StartScope(warnings.Add, x => x.Level == LogMessageType.Warning))
        using (var snapshot = new LinuxSnapshot([Path.Combine(m_volume, "data") + "/", m_plain + "/"], [], false))
        {
            File.WriteAllText(onLvm, "changed after the snapshot");

            Assert.That(Read(snapshot, onLvm), Is.EqualTo("on lvm"), "The source on LVM is read from the snapshot");
            Assert.That(Read(snapshot, notOnLvm), Is.EqualTo("not on lvm"));
            Assert.That(snapshot.ConvertToSnapshotPath(onLvm), Does.Contain("/duplicati-").And.EndsWith("/data/a.txt"));
            Assert.That(snapshot.ConvertToSnapshotPath(notOnLvm), Is.EqualTo(notOnLvm));
            Assert.That(snapshot.ConvertToLocalPath(snapshot.ConvertToSnapshotPath(onLvm)), Is.EqualTo(onLvm));
            Assert.That(snapshot.ConvertToLocalPath(notOnLvm), Is.EqualTo(notOnLvm));

            var listed = snapshot.EnumerateFilesystemEntries()
                .SelectMany(x => snapshot.EnumerateFilesystemEntries(x))
                .Select(x => x.Path)
                .ToList();
            Assert.That(listed, Is.EquivalentTo(new[] { onLvm, notOnLvm }));
        }

        Assert.That(warnings.Select(x => x.Id), Is.EqualTo(new[] { "PathNotOnLvmVolume" }));
        Assert.That(warnings[0].FormattedMessage, Does.Contain(m_plain + "/"));
        Assert.That(warnings[0].Exception?.ToString(), Does.Contain("unable to determine volume group"), "The reason is kept in the log");
        Assert.That(File.Exists(Path.Combine(m_folder, "lvremove-was-called")), Is.True, "The snapshot is removed again");
    }

    [Test]
    public void TheClosestSourceDecidesWhenSourcesAreInsideEachOther()
    {
        var onLvm = Path.Combine(m_volume, "data", "a.txt");
        var notOnLvm = Path.Combine(m_plain, "b.txt");

        // The outer folder is not on LVM, and the volume is mounted inside it
        using var snapshot = new LinuxSnapshot([m_folder + "/", Path.Combine(m_volume, "data") + "/"], [], false);
        File.WriteAllText(onLvm, "changed after the snapshot");

        Assert.That(Read(snapshot, onLvm), Is.EqualTo("on lvm"));
        Assert.That(Read(snapshot, notOnLvm), Is.EqualTo("not on lvm"));
        Assert.That(snapshot.ConvertToSnapshotPath(notOnLvm), Is.EqualTo(notOnLvm));
    }

    [Test]
    public void NoSourceOnLvmStillFails()
    {
        var ex = Assert.Catch(() => new LinuxSnapshot([m_plain + "/"], [], false).Dispose());

        Assert.That(ex?.ToString(), Does.Contain("unable to determine volume group"));
        Assert.That(File.Exists(Path.Combine(m_folder, "lvremove-was-called")), Is.False);
    }
}
