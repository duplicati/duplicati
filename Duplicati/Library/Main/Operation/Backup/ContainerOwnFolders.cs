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
using System.Text;
using Duplicati.Library.Common.IO;

namespace Duplicati.Library.Main.Operation.Backup
{
    /// <summary>
    /// Finds the folders where a container's own files can be seen again, when the files of
    /// the host are mounted into the container. Backing them up would also back up the
    /// temporary files Duplicati writes while it runs, so the backup grows without end (#5992).
    /// The folders are found from /proc/self/mountinfo, so no access to the container engine is needed.
    /// </summary>
    internal static class ContainerOwnFolders
    {
        /// <summary>
        /// The log tag for this class
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType(typeof(ContainerOwnFolders));

        /// <summary>
        /// The mount table of the current process
        /// </summary>
        private const string MOUNTINFO_PATH = "/proc/self/mountinfo";

        /// <summary>
        /// A line of the mount table
        /// </summary>
        /// <param name="Id">The id of the mount</param>
        /// <param name="ParentId">The id of the mount this one is mounted in</param>
        /// <param name="Device">The device, as major:minor</param>
        /// <param name="Root">The folder of the file system that is mounted</param>
        /// <param name="MountPoint">Where it is mounted</param>
        /// <param name="FileSystemType">The type of the file system</param>
        /// <param name="SuperOptions">The options of the file system</param>
        internal sealed record MountEntry(string Id, string ParentId, string Device, string Root, string MountPoint, string FileSystemType, string SuperOptions);

        /// <summary>
        /// Lists the folders where the container's own files can be seen again.
        /// Outside a container, or when the mount table cannot be read, nothing is returned.
        /// </summary>
        /// <returns>The folders, each ending with a directory separator</returns>
        internal static IEnumerable<string> List()
        {
            if (!OperatingSystem.IsLinux())
                return [];

            try
            {
                if (!File.Exists(MOUNTINFO_PATH))
                    return [];

                return Find(File.ReadAllLines(MOUNTINFO_PATH), Directory.Exists);
            }
            catch (Exception ex)
            {
                Logging.Log.WriteVerboseMessage(LOGTAG, "MountInfoReadFailed", "Failed to read the mount table, the container's own files are not looked for: {0}", ex.Message);
                return [];
            }
        }

        /// <summary>
        /// Finds the folders where the container's own files can be seen again.
        /// Only a root file system of the overlay type is looked at, as used by Docker and Podman.
        /// </summary>
        /// <param name="mountInfoLines">The lines of /proc/self/mountinfo</param>
        /// <param name="directoryExists">Tells if a folder exists</param>
        /// <returns>The folders, each ending with a directory separator</returns>
        internal static IEnumerable<string> Find(IEnumerable<string> mountInfoLines, Func<string, bool> directoryExists)
        {
            var mounts = mountInfoLines
                .Select(ParseLine)
                .OfType<MountEntry>()
                .ToList();

            // When several file systems are mounted on /, the last one is the one in use
            var root = mounts.LastOrDefault(m => m.MountPoint == "/");
            if (root == null || root.FileSystemType != "overlay")
                return [];

            var result = new List<string>();

            // The whole root file system of the container, mounted again by the engine and
            // visible through the host files
            result.AddRange(mounts
                .Where(m => m.MountPoint != "/" && m.Device == root.Device && m.Root == "/")
                .Select(m => m.MountPoint));

            // The folder on the host where the container writes its changes. The engine keeps
            // the writable layer and its work folder side by side, so their parent is the
            // folder of this container
            var options = ParseSuperOptions(root.SuperOptions);
            options.TryGetValue("upperdir", out var upperDir);
            options.TryGetValue("workdir", out var workDir);

            var hostFolders = new List<string>();
            if (!string.IsNullOrWhiteSpace(upperDir) && !string.IsNullOrWhiteSpace(workDir)
                && GetParent(upperDir) is { } parent && parent == GetParent(workDir))
                hostFolders.Add(parent);
            else
                hostFolders.AddRange(new[] { upperDir, workDir }.Where(x => !string.IsNullOrWhiteSpace(x))!);

            foreach (var hostFolder in hostFolders)
                foreach (var mount in mounts.Where(m => m.MountPoint != "/"))
                {
                    // The host files are mounted at the mount point, from the root of the file system
                    // or from a folder of it. The host path of the folder holds the unique name the
                    // engine gave the container, so a folder found this way is that folder
                    string? candidate = null;
                    if (mount.Root == "/")
                        candidate = mount.MountPoint + hostFolder;
                    else if (hostFolder.StartsWith(mount.Root + "/", StringComparison.Ordinal))
                        candidate = mount.MountPoint + hostFolder.Substring(mount.Root.Length);

                    if (candidate != null && directoryExists(candidate))
                        result.Add(candidate);
                }

            return result
                .Select(x => Util.AppendDirSeparator(x, "/"))
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// Gets the parent folder of a path
        /// </summary>
        /// <param name="path">The path</param>
        /// <returns>The parent folder, or null if there is none</returns>
        private static string? GetParent(string path)
        {
            var trimmed = path.TrimEnd('/');
            var index = trimmed.LastIndexOf('/');
            return index > 0 ? trimmed.Substring(0, index) : null;
        }

        /// <summary>
        /// Reads a line of /proc/self/mountinfo
        /// </summary>
        /// <param name="line">The line</param>
        /// <returns>The entry, or null if the line cannot be read</returns>
        internal static MountEntry? ParseLine(string line)
        {
            // 36 35 98:0 /mnt1 /mnt2 rw,noatime master:1 - ext3 /dev/root rw,errors=continue
            // The optional fields end with a single hyphen
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var separator = Array.IndexOf(fields, "-");
            if (separator < 6 || fields.Length < separator + 3)
                return null;

            return new MountEntry(
                fields[0],
                fields[1],
                fields[2],
                Unescape(fields[3]),
                Unescape(fields[4]),
                Unescape(fields[separator + 1]),
                fields.Length > separator + 3 ? Unescape(fields[separator + 3]) : string.Empty);
        }

        /// <summary>
        /// Splits the options of a file system into names and values
        /// </summary>
        /// <param name="options">The options, separated by commas</param>
        /// <returns>The options with a value</returns>
        private static Dictionary<string, string> ParseSuperOptions(string options)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var option in options.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var index = option.IndexOf('=');
                if (index > 0)
                    result[option.Substring(0, index)] = option.Substring(index + 1);
            }

            return result;
        }

        /// <summary>
        /// Decodes the octal escapes the kernel writes for spaces, tabs, newlines and backslashes
        /// </summary>
        /// <param name="value">The escaped value</param>
        /// <returns>The value</returns>
        private static string Unescape(string value)
        {
            if (!value.Contains('\\'))
                return value;

            var sb = new StringBuilder(value.Length);
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] == '\\' && i + 3 < value.Length && IsOctal(value[i + 1]) && IsOctal(value[i + 2]) && IsOctal(value[i + 3]))
                {
                    sb.Append((char)((value[i + 1] - '0') * 64 + (value[i + 2] - '0') * 8 + (value[i + 3] - '0')));
                    i += 3;
                }
                else
                    sb.Append(value[i]);
            }

            return sb.ToString();
        }

        /// <summary>
        /// Tells if a character is an octal digit
        /// </summary>
        /// <param name="c">The character</param>
        /// <returns>True if it is an octal digit</returns>
        private static bool IsOctal(char c) => c >= '0' && c <= '7';
    }
}
