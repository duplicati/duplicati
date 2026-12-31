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
        /// Finds the folders where a file system of the kernel is mounted.
        /// A mount that is hidden by a later one is not reported, as the folder then shows other files:
        /// either another file system mounted on the same folder, or one mounted on a folder above it.
        /// </summary>
        /// <param name="mountInfoLines">The lines of /proc/self/mountinfo</param>
        /// <returns>The folders</returns>
        internal static IEnumerable<string> Find(IEnumerable<string> mountInfoLines)
        {
            var mounts = mountInfoLines
                .Select(ContainerOwnFolders.ParseLine)
                .OfType<ContainerOwnFolders.MountEntry>()
                .ToList();

            // The mounts are grouped by the mount they are mounted in. The parent of the root is
            // not in the table, and in a chroot this is so for other mounts too
            var ids = mounts.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            var children = mounts.ToLookup(
                m => m.ParentId != m.Id && ids.Contains(m.ParentId) ? m.ParentId : string.Empty,
                StringComparer.Ordinal);

            return mounts
                .Where(m => KernelFileSystemTypes.Contains(m.FileSystemType))
                .Where(m => ReferenceEquals(FindMountAt(m.MountPoint, children, mounts.Count), m))
                .Select(m => m.MountPoint)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// Finds the mount that a path leads to, in the way the kernel does: from the root, the
        /// path enters the first mount it meets, and continues among the mounts inside that one
        /// </summary>
        /// <param name="path">The path to look up</param>
        /// <param name="children">The mounts by the id of their parent, with an empty id for those without one</param>
        /// <param name="maxDepth">The number of mounts, which stops a table with a loop in it</param>
        /// <returns>The mount, or null if the path is not in any of them</returns>
        private static ContainerOwnFolders.MountEntry? FindMountAt(string path, ILookup<string, ContainerOwnFolders.MountEntry> children, int maxDepth)
        {
            ContainerOwnFolders.MountEntry? current = null;
            for (var depth = 0; depth < maxDepth; depth++)
            {
                // The mount closest to the root is met first. Of two on the same folder, the last is on top
                ContainerOwnFolders.MountEntry? next = null;
                foreach (var m in children[current?.Id ?? string.Empty])
                    if (IsAtOrBelow(path, m.MountPoint) && (next == null || m.MountPoint.Length <= next.MountPoint.Length))
                        next = m;

                if (next == null)
                    break;

                current = next;
            }

            return current;
        }

        /// <summary>
        /// Tells if a path is a folder or lies inside it
        /// </summary>
        /// <param name="path">The path</param>
        /// <param name="folder">The folder, without a trailing separator unless it is the root</param>
        /// <returns>True if the path is the folder or inside it</returns>
        private static bool IsAtOrBelow(string path, string folder)
            => folder == "/"
                || path == folder
                || (path.Length > folder.Length && path[folder.Length] == '/' && path.StartsWith(folder, StringComparison.Ordinal));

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
