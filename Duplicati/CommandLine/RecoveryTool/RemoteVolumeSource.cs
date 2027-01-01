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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.Utility;

namespace Duplicati.CommandLine.RecoveryTool
{
    /// <summary>
    /// The files of a backup on the remote storage, downloaded to a temporary folder as they are needed
    /// </summary>
    internal sealed class RemoteVolumeSource : IDisposable
    {
        private readonly Library.Interface.IBackend m_backend;
        private readonly TempFolder m_folder = new TempFolder();
        private readonly string m_path;
        private readonly Dictionary<string, string?> m_options;
        private readonly string? m_passphrase;
        // The remote files, by the name they have once decrypted, which is the name the index has
        private readonly Dictionary<string, (string RemoteName, IParsedVolume Parsed, long Size)> m_blockfiles = new(StringComparer.Ordinal);
        private readonly List<(DateTime Time, string RemoteName, IParsedVolume Parsed)> m_listfiles = new();
        private readonly HashSet<string> m_downloaded = new(StringComparer.Ordinal);

        /// <summary>
        /// The number of block files downloaded, counting a file again when it is downloaded again
        /// </summary>
        public int Downloads { get; private set; }

        /// <summary>
        /// The number of block files on the remote storage
        /// </summary>
        public int BlockFileCount => m_blockfiles.Count;

        /// <summary>
        /// The temporary folder the files are downloaded to
        /// </summary>
        public string Folder => m_path;

        /// <summary>
        /// Checks if an argument names a remote storage and not a local folder
        /// </summary>
        /// <param name="arg">The argument</param>
        /// <returns><c>true</c> if the argument is a URL; a folder that exists wins, so that a folder that looks like a URL can still be used</returns>
        public static bool IsRemoteUrl(string arg)
            => !Directory.Exists(arg) && arg.Contains("://", StringComparison.Ordinal);

        private RemoteVolumeSource(Library.Interface.IBackend backend, Dictionary<string, string?> options)
        {
            m_backend = backend;
            m_path = (string?)m_folder ?? throw new InvalidOperationException("No temporary folder");
            m_options = options;
            options.TryGetValue("passphrase", out m_passphrase);
        }

        /// <summary>
        /// Lists the remote storage
        /// </summary>
        /// <param name="url">The remote storage</param>
        /// <param name="options">The options</param>
        /// <returns>The source, or <c>null</c> after writing why the remote storage cannot be used</returns>
        public static RemoteVolumeSource? Create(string url, Dictionary<string, string?> options)
        {
            var backend = Library.DynamicLoader.BackendLoader.GetBackend(url, options);
            if (backend == null)
            {
                Console.WriteLine("Backend not found: {0}{1}Backends supported: {2}", url, Environment.NewLine, string.Join(", ", Library.DynamicLoader.BackendLoader.Keys));
                return null;
            }

            var source = new RemoteVolumeSource(backend, options);
            try
            {
                Console.WriteLine("Listing files on backend: {0} ...", backend.ProtocolKey);
                var encrypted = false;
                foreach (var file in backend.ListAsync(CancellationToken.None).ToBlockingEnumerable())
                {
                    var p = VolumeBase.ParseFilename(file);
                    if (p == null || p.IsParity)
                        continue;

                    // The name becomes the name of a local file, so it has to be a plain filename
                    if (file.Name != Path.GetFileName(file.Name) || file.Name.IndexOf('/') >= 0 || file.Name.IndexOf('\\') >= 0 || Path.IsPathRooted(file.Name))
                        continue;

                    if (p.FileType == Library.Main.RemoteVolumeType.Blocks)
                        source.m_blockfiles[Index.DecryptedName(file.Name, p)] = (file.Name, p, file.Size);
                    else if (p.FileType == Library.Main.RemoteVolumeType.Files)
                        source.m_listfiles.Add((p.Time, file.Name, p));
                    else
                        continue;

                    encrypted |= p.EncryptionModule != null;
                }

                Console.WriteLine("Found {0} block files and {1} list files", source.m_blockfiles.Count, source.m_listfiles.Count);

                if (encrypted && string.IsNullOrWhiteSpace(source.m_passphrase))
                {
                    Console.WriteLine("The files are encrypted, try adding --passphrase to decrypt them");
                    source.Dispose();
                    return null;
                }

                source.m_listfiles.Sort((a, b) => b.Time.CompareTo(a.Time));
                return source;
            }
            catch
            {
                source.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Downloads the list file of a version
        /// </summary>
        /// <param name="version">The number, filename or time of the version, or <c>null</c> for the most recent one</param>
        /// <returns>The path of the downloaded list file</returns>
        /// <exception cref="Library.Interface.UserInformationException">There is no such version</exception>
        public string FetchListFile(string? version)
        {
            if (m_listfiles.Count == 0)
                throw new Library.Interface.UserInformationException("No dlist files were found on the remote storage, so there are no versions.", "RecoveryToolNoListFiles");

            (DateTime Time, string RemoteName, IParsedVolume Parsed) selected;
            if (version == null)
            {
                selected = m_listfiles[0];
                Console.WriteLine("Using set 0 with timestamp {0}", selected.Time.ToLocalTime());
            }
            else if (m_listfiles.Any(x => x.RemoteName == version || Index.DecryptedName(x.RemoteName, x.Parsed) == version))
                selected = m_listfiles.First(x => x.RemoteName == version || Index.DecryptedName(x.RemoteName, x.Parsed) == version);
            else if (int.TryParse(version, out var index))
            {
                if (index < 0 || index >= m_listfiles.Count)
                    throw new Library.Interface.UserInformationException(string.Format("Valid range for version is 0 to {0}", m_listfiles.Count - 1), "RecoveryToolInvalidVersion");
                selected = m_listfiles[index];
            }
            else
            {
                var parsedtime = Timeparser.ParseTimeInterval(version, DateTime.Now, true);
                selected = m_listfiles.OrderBy(x => Math.Abs((x.Time - parsedtime).TotalSeconds)).First();
                Console.WriteLine("Selected time {0}", selected.Time);
            }

            var local = Path.Combine(m_path, Index.DecryptedName(selected.RemoteName, selected.Parsed));
            Console.Write("Downloading {0} ...", selected.RemoteName);
            using (var tf = Index.DownloadAndDecrypt(m_backend, selected.RemoteName, selected.Parsed, m_passphrase, m_options, false))
                File.Copy(tf, local, true);
            Console.WriteLine(" done!");
            return local;
        }

        /// <summary>
        /// Downloads a block file to the temporary folder, unless it is there
        /// </summary>
        /// <param name="filename">The name the block file has in the index. It is only used to look up a file that the remote storage lists</param>
        /// <returns>The path of the block file, or <c>null</c> if the remote storage has no such file</returns>
        public string? FetchBlockFile(string filename)
        {
            if (!m_blockfiles.TryGetValue(filename, out var remote))
                return null;

            var local = Path.Combine(m_path, filename);
            if (m_downloaded.Contains(filename))
                return local;

            Console.Write(" downloading {0} ({1}) ...", remote.RemoteName, Library.Utility.Utility.FormatSizeString(remote.Size));
            // The intact blocks of a damaged file can still be restored, and each restored file is checked by its hash
            using (var tf = Index.DownloadAndDecrypt(m_backend, remote.RemoteName, remote.Parsed, m_passphrase, m_options, true))
                File.Copy(tf, local, true);

            m_downloaded.Add(filename);
            Downloads++;
            return local;
        }

        /// <summary>
        /// Deletes a downloaded block file that is no longer open
        /// </summary>
        /// <param name="filename">The name the block file has in the index</param>
        public void Release(string filename)
        {
            if (!m_downloaded.Remove(filename))
                return;

            try { File.Delete(Path.Combine(m_path, filename)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            m_backend.Dispose();
            m_folder.Dispose();
        }
    }
}
