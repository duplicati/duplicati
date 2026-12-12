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
using System.Linq;
using System.Collections.Generic;
using Duplicati.Library.Common.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.IO;

namespace Duplicati.Server
{
    public static class SpecialFolders
    {
        /// <summary>
        /// All special folders, including those that are only known so a source that uses them can be found
        /// </summary>
        public static readonly Serializable.TreeNode[] Nodes;
        /// <summary>
        /// The special folders to offer when picking a folder
        /// </summary>
        public static readonly Serializable.TreeNode[] ListedNodes;
        private static readonly Dictionary<string, string> PathMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> DisplayMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static string ExpandEnvironmentVariables(string path)
        {
            foreach (var n in Nodes)
                if (path.StartsWith(n.id, StringComparison.Ordinal))
                    path = path.Replace(n.id, n.resolvedpath);
            // Expand Windows %VAR% (undefined is left literal - unchanged legacy behavior)
            path = Environment.ExpandEnvironmentVariables(path);
            // Additionally expand native $VAR / ${VAR} on non-Windows platforms
            return Library.Utility.Utility.ExpandEnvironmentVariablesNative(path);
        }

        public static string? ExpandEnvironmentVariablesRegexp(string path)
        {
            // The double expand is to use both the special folder names,
            // which are not in the environment, as well as allow expansion
            // of values found in the environment

            return
                Library.Utility.Utility.ExpandEnvironmentVariablesRegexp(path, name =>
                {
                    string? res = string.Empty;
                    if (name != null && !PathMap.TryGetValue(name, out res))
                        res = Environment.GetEnvironmentVariable(name);

                    return res;
                });
        }

        public static string? TranslateToPath(string str)
        {
            string? res;
            if (PathMap.TryGetValue(str, out res))
                return res;

            return null;
        }

        public static string? TranslateToDisplayString(string str)
        {
            string? res;
            if (DisplayMap.TryGetValue(str, out res))
                return res;

            return null;
        }

        /// <summary>
        /// The node kind prefix for the user's special folders
        /// </summary>
        private const string SpecialKindPrefix = "special:";

        /// <summary>
        /// The node kind for a QNAP shared folder
        /// </summary>
        private const string QnapShareKind = "qnap:share";

        /// <summary>
        /// Gets the node kind for a special folder token, e.g. <c>special:my_documents</c> for <c>%MY_DOCUMENTS%</c>
        /// </summary>
        private static string KindForToken(string id)
            => SpecialKindPrefix + id.Trim('%').ToLowerInvariant();

        private static void TryAdd(List<Serializable.TreeNode> lst, System.Environment.SpecialFolder folder, string id, string display)
        {
            try
            {
                TryAdd(lst, System.Environment.GetFolderPath(folder), id, display);
            }
            catch
            {
            }
        }

        private static void TryAdd(List<Serializable.TreeNode> lst, string? folder, string id, string display)
            => TryAdd(lst, folder, id, display, KindForToken(id));

        private static void TryAdd(List<Serializable.TreeNode> lst, string? folder, string id, string display, string kind)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(folder) && System.IO.Path.IsPathRooted(folder) && System.IO.Directory.Exists(folder))
                {
                    if (!PathMap.ContainsKey(id))
                    {
                        lst.Add(new Serializable.TreeNode()
                        {
                            id = id,
                            text = display,
                            leaf = false,
                            iconCls = "x-tree-icon-special",
                            kind = kind,
                            resolvedpath = folder
                        });

                        PathMap[id] = folder;
                        DisplayMap[id] = display;
                    }
                }
            }
            catch
            {
            }
        }

        static SpecialFolders()
        {
            var lst = new List<Serializable.TreeNode>();

            if (OperatingSystem.IsWindows())
            {
                TryAdd(lst, Environment.SpecialFolder.MyDocuments, "%MY_DOCUMENTS%", "My Documents");
                TryAdd(lst, Environment.SpecialFolder.MyMusic, "%MY_MUSIC%", "My Music");
                TryAdd(lst, Environment.SpecialFolder.MyPictures, "%MY_PICTURES%", "My Pictures");
                TryAdd(lst, Environment.SpecialFolder.MyVideos, "%MY_VIDEOS%", "My Videos");
                TryAdd(lst, Environment.SpecialFolder.DesktopDirectory, "%DESKTOP%", "Desktop");
                TryAdd(lst, Environment.SpecialFolder.ApplicationData, "%APPDATA%", "Application Data");
                TryAdd(lst, Environment.SpecialFolder.UserProfile, "%HOME%", "Home");

                try
                {
                    // PInvoke to get the download folder
                    TryAdd(lst, Library.Utility.SHGetFolder.DownloadFolder, "%MY_DOWNLOADS%", "Downloads");
                }
                catch
                {
                }

                try
                {
                    // In case the UserProfile member points to junk
                    // A missing variable throws, and is ignored below
                    TryAdd(lst, System.IO.Path.Combine(Environment.GetEnvironmentVariable("HOMEDRIVE")!, Environment.GetEnvironmentVariable("HOMEPATH")!), "%HOME%", "Home");
                }
                catch
                {
                }

            }
            else if (QnapSharedFolders.IsQnapPackage)
            {
                // The package runs with the QTS share root as its home folder,
                // where the user folders of a desktop system have no meaning.
                // What a NAS user backs up is the shared folders, so those are
                // the special folders, resolved to the folder on the data volume
                // rather than the symlink in the share root, which a backup
                // would store as a bare link
                foreach (var share in QnapSharedFolders.Enumerate(QnapSharedFolders.DefaultShareRoot))
                    TryAdd(lst, share.Path, QnapSharedFolders.TokenFor(share.Name), share.Name, QnapShareKind);
            }
            else
            {
                var homedir = Environment.GetEnvironmentVariable("HOME");
                if (string.IsNullOrWhiteSpace(homedir))
                    homedir = System.Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

                TryAdd(lst, Environment.SpecialFolder.MyDocuments, "%MY_DOCUMENTS%", "Documents");
                TryAdd(lst, Environment.SpecialFolder.MyMusic, "%MY_MUSIC%", "Music");
                TryAdd(lst, Environment.SpecialFolder.MyPictures, "%MY_PICTURES%", "Pictures");
                TryAdd(lst, Environment.SpecialFolder.DesktopDirectory, "%DESKTOP%", "Desktop");
                TryAdd(lst, Environment.GetEnvironmentVariable("HOME"), "%HOME%", "Home");
                TryAdd(lst, Environment.SpecialFolder.UserProfile, "%HOME%", "Home");
                TryAdd(lst, Path.Combine(homedir, "Movies"), "%MY_MOVIES%", "Movies");
                TryAdd(lst, Path.Combine(homedir, "Downloads"), "%MY_DOWNLOADS%", "Downloads");
                TryAdd(lst, Path.Combine(homedir, "Public"), "%MY_PUBLIC%", "Public");
            }

            // The special folders above are those of the account the server runs as. A server that
            // runs as a service offers the home folders of the users as well. They are known in any
            // case, so a backup that uses them keeps working if the server later runs as a user
            var userHomes = new List<Serializable.TreeNode>();
            if (!QnapSharedFolders.IsQnapPackage)
                foreach (var home in UserHomeFolders.Enumerate())
                    TryAdd(userHomes, home.Path, UserHomeFolders.TokenFor(home.Name), $"Home ({home.Name})", UserHomeFolders.NodeKind);

            Nodes = [.. lst, .. userHomes];
            ListedNodes = userHomes.Count > 0 && UserHomeFolders.RunsAsSystemAccount() ? Nodes : lst.ToArray();
        }

        public static Dictionary<string, string> GetSourceNames(Serialization.Interface.IBackup backup)
        {
            if (backup.Sources == null || backup.Sources.Length == 0)
                return new Dictionary<string, string>();

            return backup.Sources.Distinct().Where(x => !string.IsNullOrWhiteSpace(x) && !x.StartsWith("@")).Select(x =>
            {
                var sp = SpecialFolders.TranslateToDisplayString(x);
                if (sp != null)
                    return new KeyValuePair<string, string>(x, sp);

                x = SpecialFolders.ExpandEnvironmentVariables(x);
                try
                {
                    var nx = x;
                    if (nx.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal))
                        nx = nx.Substring(0, nx.Length - 1);
                    var n = SystemIO.IO_OS.PathGetFileName(nx);
                    if (!string.IsNullOrWhiteSpace(n))
                        return new KeyValuePair<string, string>(x, n);
                }
                catch
                {
                }

                if (x.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal) && x.Length > 1)
                    return new KeyValuePair<string, string>(x, x.Substring(0, x.Length - 1).Substring(x.Substring(0, x.Length - 1).LastIndexOf("/", StringComparison.Ordinal) + 1));
                else
                    return new KeyValuePair<string, string>(x, x);

            }).DistinctBy(x => x.Key)
            .ToDictionary(x => x.Key, x => x.Value);
        }
    }
}

