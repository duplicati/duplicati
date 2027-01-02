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
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Utility;

namespace Duplicati.CommandLine.RecoveryTool
{
    public static class Index
    {
        /// <summary>
        /// The name of the manifest that each volume has
        /// </summary>
        private const string MANIFEST_FILENAME = "manifest";

        public static int Run(List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter filter)
        {
            if (args.Count != 2)
            {
                Console.WriteLine("Invalid argument count ({0} expected 2): {1}{2}", args.Count, Environment.NewLine, string.Join(Environment.NewLine, args));
                return 100;
            }

            if (RemoteVolumeSource.IsRemoteUrl(args[1]))
                return RunRemote(args[1], options);

            var folder = Path.GetFullPath(args[1]);

            if (!Directory.Exists(folder))
            {
                Console.WriteLine("Folder not found: {0}", folder);
                return 100;
            }

            Directory.SetCurrentDirectory(folder);

            SortedSet<string> ix_sorted = new SortedSet<string>(StringComparer.Ordinal);
            string? ixfile;
            options.TryGetValue("indexfile", out ixfile);
            if (string.IsNullOrWhiteSpace(ixfile))
                ixfile = "index.txt";

            ixfile = Path.GetFullPath(ixfile);

            var filecount = Directory.EnumerateFiles(folder).Count();

            Console.WriteLine("Processing {0} files", filecount);

            var i = 0;
            var errors = 0;
            var totalblocks = 0L;
            var files = 0;
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                Console.Write("{0}: {1}", i, file);

                try
                {
                    var p = Library.Main.Volumes.VolumeBase.ParseFilename(Path.GetFileName(file));
                    if (p == null)
                    {
                        Console.WriteLine(" - Not a Duplicati file, ignoring");
                        continue;
                    }

                    if (p.IsParity)
                    {
                        Console.WriteLine(" - Parity file, skipping");
                        continue;
                    }

                    if (p.FileType != Library.Main.RemoteVolumeType.Blocks)
                    {
                        Console.WriteLine(" - Filetype {0}, skipping", p.FileType);
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(p.EncryptionModule))
                    {
                        Console.WriteLine(" - Encrypted, skipping");
                        continue;
                    }

                    var filekey = Path.GetFileName(file);

                    var blocks = 0;
                    using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var cp = ModuleHelper.GetCompressionModule(p.CompressionModule, stream, Library.Interface.ArchiveMode.Read, options))
                    {
                        foreach (var f in cp.ListFiles(""))
                        {
                            ix_sorted.Add($"{Library.Utility.Utility.Base64UrlToBase64Plain(f)}, {filekey}");
                            blocks++;
                        }

                        files++;
                        totalblocks += blocks;

                        Console.Write(" {0} hashes found, sorting ...", blocks);

                        Console.WriteLine(" done!");

                        Console.Write("Merging {0} hashes ...", totalblocks);

                        Console.WriteLine(" done!");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine(" error: {0}", ex);
                    errors++;
                }

                i++;
            }

            WriteIndex(ref ix_sorted, ixfile);
            Console.WriteLine("Processed {0} files and found {1} hashes", files, totalblocks);
            if (errors > 0)
                Console.WriteLine("Experienced {0} errors", errors);

            return 0;
        }

        /// <summary>
        /// Builds the index from the index files on the remote storage, without downloading the block files they describe
        /// </summary>
        /// <param name="url">The remote storage</param>
        /// <param name="options">The options</param>
        /// <returns>The exit code</returns>
        private static int RunRemote(string url, Dictionary<string, string?> options)
        {
            options.TryGetValue("indexfile", out var ixfile);
            if (string.IsNullOrWhiteSpace(ixfile))
                ixfile = "index.txt";

            ixfile = Path.GetFullPath(ixfile);
            options.TryGetValue("passphrase", out var passphrase);

            using var backend = Library.DynamicLoader.BackendLoader.GetBackend(url, options);
            if (backend == null)
            {
                Console.WriteLine("Backend not found: {0}{1}Backends supported: {2}", url, Environment.NewLine, string.Join(", ", Library.DynamicLoader.BackendLoader.Keys));
                return 100;
            }

            Console.WriteLine("Listing files on backend: {0} ...", backend.ProtocolKey);
            var lst = backend.ListAsync(CancellationToken.None).ToBlockingEnumerable().ToList();
            Console.WriteLine("Found {0} files", lst.Count);

            // The block files that exist, by the name they have once decrypted, as the restore reads them
            var blockfiles = new Dictionary<string, (string RemoteName, Library.Main.Volumes.IParsedVolume Parsed)>(StringComparer.Ordinal);
            var indexfiles = new List<(string RemoteName, Library.Main.Volumes.IParsedVolume Parsed)>();
            foreach (var file in lst)
            {
                var p = Library.Main.Volumes.VolumeBase.ParseFilename(file);
                if (p == null || p.IsParity)
                    continue;

                if (p.FileType == Library.Main.RemoteVolumeType.Blocks)
                    blockfiles[DecryptedName(file.Name, p)] = (file.Name, p);
                else if (p.FileType == Library.Main.RemoteVolumeType.Index)
                    indexfiles.Add((file.Name, p));
            }

            Console.WriteLine("Found {0} block files and {1} index files", blockfiles.Count, indexfiles.Count);

            if (string.IsNullOrWhiteSpace(passphrase) && blockfiles.Values.Concat(indexfiles).Any(x => x.Parsed.EncryptionModule != null))
            {
                Console.WriteLine("The files are encrypted, try adding --passphrase to decrypt them");
                return 100;
            }

            var ix_sorted = new SortedSet<string>(StringComparer.Ordinal);
            var described = new HashSet<string>(StringComparer.Ordinal);
            var missing = new SortedSet<string>(StringComparer.Ordinal);
            var errors = 0;
            var i = 0;

            foreach (var (remotename, p) in indexfiles)
            {
                Console.Write("{0}: {1}", i++, remotename);
                try
                {
                    using var tf = DownloadAndDecrypt(backend, remotename, p, passphrase, options, false);
                    var parsedoptions = new Library.Main.Options(new Dictionary<string, string?>(options));
                    Library.Main.Volumes.VolumeReaderBase.UpdateOptionsFromManifest(p.CompressionModule, tf, parsedoptions, remotename);

                    var blocks = 0L;
                    using (var reader = new Library.Main.Volumes.IndexVolumeReader(p.CompressionModule, tf, parsedoptions, 0, remotename))
                        foreach (var volume in reader.Volumes)
                        {
                            // The name is read from the file, so it is only used to look up a file that the storage lists
                            var vp = Library.Main.Volumes.VolumeBase.ParseFilename(volume.Filename);
                            var filekey = vp == null ? null : DecryptedName(volume.Filename, vp);
                            if (filekey == null || !blockfiles.ContainsKey(filekey))
                            {
                                missing.Add(volume.Filename);
                                continue;
                            }

                            // A block file is taken as described only when its whole list was read
                            var lines = volume.Blocks.Select(block => $"{block.Key}, {filekey}").ToList();
                            ix_sorted.UnionWith(lines);
                            described.Add(filekey);
                            blocks += lines.Count;
                        }

                    Console.WriteLine(" {0} hashes found", blocks);
                }
                catch (Exception ex)
                {
                    Console.WriteLine(" error: {0}", ex);
                    errors++;
                }
            }

            // The index files are not needed for a backup to work, so one can be lost or wrong without
            // anyone noticing. A block file that none of them describes is read itself
            foreach (var (filekey, (remotename, p)) in blockfiles.Where(x => !described.Contains(x.Key)).OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                Console.Write("{0}: {1} - not described by an index file, downloading ({2})...", i++, remotename, Library.Utility.Utility.FormatSizeString(lst.First(x => x.Name == remotename).Size));
                try
                {
                    using var tf = DownloadAndDecrypt(backend, remotename, p, passphrase, options, false);
                    var blocks = 0L;
                    using (var stream = new FileStream(tf, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var cp = ModuleHelper.GetCompressionModule(p.CompressionModule, stream, Library.Interface.ArchiveMode.Read, options))
                        foreach (var f in cp.ListFiles(""))
                        {
                            // The manifest is not a block, and an index file does not list it either
                            if (f == MANIFEST_FILENAME)
                                continue;

                            ix_sorted.Add($"{Library.Utility.Utility.Base64UrlToBase64Plain(f)}, {filekey}");
                            blocks++;
                        }

                    Console.WriteLine(" {0} hashes found", blocks);
                }
                catch (Exception ex)
                {
                    Console.WriteLine(" error: {0}", ex);
                    errors++;
                }
            }

            WriteIndex(ref ix_sorted, ixfile);
            Console.WriteLine("Processed {0} index files and {1} block files, and found {2} hashes", indexfiles.Count, blockfiles.Count, ix_sorted.Count);

            foreach (var name in missing)
                Console.WriteLine("WARNING: An index file describes {0}, which is not on the remote storage", name);

            if (errors > 0)
            {
                Console.WriteLine("Experienced {0} errors", errors);
                return 200;
            }

            return 0;
        }

        /// <summary>
        /// Gets the name a remote file has after it is decrypted
        /// </summary>
        /// <param name="remotename">The name of the remote file</param>
        /// <param name="parsed">The parsed name</param>
        /// <returns>The name without the extension of the encryption module</returns>
        internal static string DecryptedName(string remotename, Library.Main.Volumes.IParsedVolume parsed)
            => parsed.EncryptionModule == null
                ? remotename
                : remotename.Substring(0, remotename.Length - parsed.EncryptionModule.Length - 1);

        /// <summary>
        /// Downloads a remote file to a temporary file, and decrypts it if it is encrypted
        /// </summary>
        /// <param name="backend">The remote storage</param>
        /// <param name="remotename">The name of the remote file</param>
        /// <param name="parsed">The parsed name</param>
        /// <param name="passphrase">The passphrase</param>
        /// <param name="options">The options</param>
        /// <param name="keepPartial"><c>true</c> to return what could be decrypted of a damaged file, if that is anything</param>
        /// <returns>The temporary file</returns>
        internal static TempFile DownloadAndDecrypt(Library.Interface.IBackend backend, string remotename, Library.Main.Volumes.IParsedVolume parsed, string? passphrase, Dictionary<string, string?> options, bool keepPartial)
        {
            var tf = new TempFile();
            try
            {
                backend.GetAsync(remotename, tf, CancellationToken.None).Await();
                if (parsed.EncryptionModule == null)
                    return tf;

                var decrypted = new TempFile();
                try
                {
                    using (var m = ModuleHelper.GetEncryptionModule(parsed.EncryptionModule, passphrase, options))
                        m.Decrypt(tf, decrypted);
                }
                catch (Exception ex) when (keepPartial && new FileInfo(decrypted).Length > 0)
                {
                    // Nothing is decrypted with a wrong passphrase
                    Console.Write(" the file is damaged ({0}), keeping the {1} that could be decrypted ...", ex.Message, Library.Utility.Utility.FormatSizeString(new FileInfo(decrypted).Length));
                }
                catch
                {
                    decrypted.Dispose();
                    throw;
                }

                tf.Dispose();
                return decrypted;
            }
            catch
            {
                tf.Dispose();
                throw;
            }
        }

        private static void WriteIndex(ref SortedSet<string> sorted_set, string file1)
        {
            using (var sw = new StreamWriter(file1))
            {
                foreach (string line in sorted_set)
                {
                    sw.WriteLine(line);
                }
            }
        }
    }
}