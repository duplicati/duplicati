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

namespace Duplicati.Library.Main.Operation.Backup
{
    /// <summary>
    /// Finds the folders where the Linux kernel shows its own state as files, such as /proc and /sys.
    /// These files are not stored anywhere, so there is nothing to restore, and some report a size
    /// that was never meant to be read: /proc/kcore is as large as the address space, which gave a
    /// source size of hundreds of terabytes for a backup of / (#3536).
    /// The folders are found from /proc/self/mountinfo, so a file system mounted elsewhere, as for
    /// a chroot or a container, is found as well.
    /// </summary>
    internal static class VirtualFileSystems
    {
        /// <summary>
        /// The log tag for this class
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType(typeof(VirtualFileSystems));

        /// <summary>
        /// The mount table of the current process
        /// </summary>
        private const string MOUNTINFO_PATH = "/proc/self/mountinfo";

        /// <summary>
        /// The types of the file systems that only show the state of the kernel.
        /// File systems that hold files in memory, such as tmpfs, are not among them,
        /// as the files in them are written by programs and users.
        /// </summary>
        private static readonly HashSet<string> KernelFileSystemTypes = new(StringComparer.Ordinal)
        {
            "proc",
            "sysfs",
            "devtmpfs",
            "devpts",
            "cgroup",
            "cgroup2",
            "securityfs",
            "selinuxfs",
            "debugfs",
            "tracefs",
            "pstore",
            "bpf",
            "configfs",
            "fusectl",
            "mqueue",
            "hugetlbfs",
            "binfmt_misc",
            "efivarfs",
        };

        /// <summary>
        /// Lists the folders where a file system of the kernel is mounted.
        /// On other systems than Linux, or when the mount table cannot be read, nothing is returned.
        /// </summary>
        /// <returns>The folders</returns>
        internal static IEnumerable<string> List()
        {
            if (!OperatingSystem.IsLinux())
                return [];

            try
            {
                if (!File.Exists(MOUNTINFO_PATH))
                    return [];

                return Find(File.ReadAllLines(MOUNTINFO_PATH));
            }
            catch (Exception ex)
            {
                Logging.Log.WriteVerboseMessage(LOGTAG, "MountInfoReadFailed", "Failed to read the mount table, the file systems of the kernel are not looked for: {0}", ex.Message);
                return [];
            }
        }

        /// <summary>
        /// Finds the folders where a file system of the kernel is mounted
        /// </summary>
        /// <param name="mountInfoLines">The lines of /proc/self/mountinfo</param>
        /// <returns>The folders</returns>
        internal static IEnumerable<string> Find(IEnumerable<string> mountInfoLines)
            => mountInfoLines
                .Select(ContainerOwnFolders.ParseLine)
                .OfType<ContainerOwnFolders.MountEntry>()
                // When several file systems are mounted on a folder, the last one is the one in use
                .GroupBy(m => m.MountPoint, StringComparer.Ordinal)
                .Select(g => g.Last())
                .Where(m => KernelFileSystemTypes.Contains(m.FileSystemType))
                .Select(m => m.MountPoint)
                .ToList();

        /// <summary>
        /// Removes the folders that are inside another folder of the list, as leaving out the
        /// outer folder leaves them out too
        /// </summary>
        /// <param name="folders">The folders, each ending with a directory separator</param>
        /// <returns>The outermost folders</returns>
        internal static IEnumerable<string> Outermost(IEnumerable<string> folders)
        {
            var all = folders.Distinct(StringComparer.Ordinal).ToList();
            return all
                .Where(f => !all.Any(o => o.Length < f.Length && f.StartsWith(o, StringComparison.Ordinal)))
                .ToList();
        }
    }
}
