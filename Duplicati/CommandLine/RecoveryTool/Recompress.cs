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

using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.Utility;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.CommandLine.RecoveryTool
{
    public static class Recompress
    {
        public static int Run(List<string> args, Dictionary<string, string?> options, Library.Utility.IFilter filter)
        {
            if (args.Count != 4)
            {
                Console.WriteLine("Invalid argument count ({0} expected 4): {1}{2}", args.Count, Environment.NewLine, string.Join(Environment.NewLine, args));
                return 100;
            }

            string target_compr_module = args[1];

            if (!Library.DynamicLoader.CompressionLoader.Keys.Contains(target_compr_module))
            {
                Console.WriteLine("Target compression module not found: {0}{1}Modules supported: {2}", args[1], Environment.NewLine, string.Join(", ", Library.DynamicLoader.CompressionLoader.Keys));
                return 100;
            }

            var m_Options = new Options(options);
            RestoreOptionsFromLocalDatabaseIfAvailable(args[2], m_Options);

            using (var backend = Library.DynamicLoader.BackendLoader.GetBackend(args[2], options))
            {
                if (backend == null)
                {
                    Console.WriteLine("Backend not found: {0}{1}Backends supported: {2}", args[2], Environment.NewLine, string.Join(", ", Library.DynamicLoader.BackendLoader.Keys));
                    return 100;
                }

                var targetfolder = Path.GetFullPath(args[3]);

                if (!Directory.Exists(args[3]))
                {
                    Console.WriteLine("Creating target folder: {0}", targetfolder);
                    Directory.CreateDirectory(targetfolder);
                }

                Console.WriteLine("Listing files on backend: {0} ...", backend.ProtocolKey);

                var rawlist = backend.ListAsync(CancellationToken.None).ToBlockingEnumerable().ToList();

                Console.WriteLine("Found {0} files at remote storage", rawlist.Count);

                var i = 0;
                var downloaded = 0;
                var reuploaded = 0;
                var errors = 0;
                var needspass = 0;

                var remotefiles =
                    (from x in rawlist
                     let n = VolumeBase.ParseFilename(x)
                     where n != null && !n.IsParity && n.Prefix == m_Options.Prefix
                     select n).ToArray(); //ToArray() ensures that we do not remote-request it multiple times

                if (remotefiles.Length == 0)
                {
                    if (rawlist.Count == 0)
                        Console.WriteLine("No files were found at the remote location, perhaps the target url is incorrect?");
                    else
                    {
                        var tmp =
                            (from x in rawlist
                             let n = VolumeBase.ParseFilename(x)
                             where
                                 n != null
                             select n.Prefix).ToArray();

                        var types = tmp.Distinct().ToArray();
                        if (tmp.Length == 0)
                            Console.WriteLine("Found {0} files at the remote storage, but none that could be parsed", rawlist.Count);
                        else if (types.Length == 1)
                            Console.WriteLine("Found {0} parse-able files with the prefix {1}, did you forget to set the backup prefix?", tmp.Length, types[0]);
                        else
                            Console.WriteLine("Found {0} parse-able files (of {1} files) with different prefixes: {2}, did you forget to set the backup prefix?", tmp.Length, rawlist.Count, string.Join(", ", types));
                    }

                    return 100;
                }

                bool reencrypt = Library.Utility.Utility.ParseBoolOption(options, "reencrypt");
                bool reupload = Library.Utility.Utility.ParseBoolOption(options, "reupload");
                bool addEncryption = Library.Utility.Utility.ParseBoolOption(options, "add-encryption");
                var reencryptPassphrase = string.IsNullOrWhiteSpace(m_Options.NewPassphrase) ? m_Options.Passphrase : m_Options.NewPassphrase;

                // The new passphrase is only used when a file is encrypted here. Without one of these options
                // every file would be stored without encryption, which is not what the new passphrase asks for.
                if (!string.IsNullOrWhiteSpace(m_Options.NewPassphrase) && !reencrypt && !addEncryption)
                {
                    Console.WriteLine("The --new-passphrase option requires --reencrypt or --add-encryption, without them no file is encrypted with it");
                    return 100;
                }

                string? addEncryptionModule = null;
                string? addEncryptionExtension = null;
                if (addEncryption)
                {
                    if (string.IsNullOrWhiteSpace(reencryptPassphrase))
                    {
                        Console.WriteLine("The --add-encryption option requires --passphrase or --new-passphrase");
                        return 100;
                    }

                    // The local database may have set --no-encryption, so read the module name directly
                    m_Options.RawOptions.TryGetValue("encryption-module", out var requestedEncryptionModule);
                    addEncryptionModule = Library.DynamicLoader.EncryptionLoader.GetCanonicalKey(string.IsNullOrWhiteSpace(requestedEncryptionModule) ? "aes" : requestedEncryptionModule);
                    if (!Library.DynamicLoader.EncryptionLoader.Keys.Contains(addEncryptionModule))
                    {
                        Console.WriteLine("Encryption module not found: {0}{1}Modules supported: {2}", addEncryptionModule, Environment.NewLine, string.Join(", ", Library.DynamicLoader.EncryptionLoader.Keys));
                        return 100;
                    }

                    using (var m = ModuleHelper.GetEncryptionModule(addEncryptionModule, reencryptPassphrase, options))
                        addEncryptionExtension = m.FilenameExtension;
                }

                // Needs order (Files or Blocks) and Indexes as last because indexes content will be adjusted based on recompressed blocks
                var files = remotefiles.Where(a => a.FileType == RemoteVolumeType.Files).ToArray();
                var blocks = remotefiles.Where(a => a.FileType == RemoteVolumeType.Blocks).ToArray();
                var indexes = remotefiles.Where(a => a.FileType == RemoteVolumeType.Index).ToArray();

                remotefiles = files.Concat(blocks).ToArray().Concat(indexes).ToArray();

                var retainedReuploadedBlockFiles = new List<string>();

                Console.WriteLine("Found {0} files which belongs to backup with prefix {1}", remotefiles.Count(), m_Options.Prefix);

                var unencryptedCount = remotefiles.Count(a => a.EncryptionModule == null);
                if (reencrypt && !addEncryption && unencryptedCount > 0)
                    Console.WriteLine("Warning: {0} of {1} files are not encrypted, so --reencrypt has no effect on them and they stay unencrypted, use --add-encryption to encrypt them", unencryptedCount, remotefiles.Count());
                else if (reupload && !reencrypt && unencryptedCount < remotefiles.Count())
                    Console.WriteLine("Warning: {0} of {1} files are encrypted, and without --reencrypt they are uploaded without encryption", remotefiles.Count() - unencryptedCount, remotefiles.Count());

                foreach (var remoteFile in remotefiles)
                {
                    try
                    {
                        // The volumes are parsed from the listed files, so each has its file
                        Console.Write("{0}/{1}: {2}", ++i, remotefiles.Count(), remoteFile.File!.Name);

                        var localFileSource = Path.Combine(targetfolder, remoteFile.File.Name);
                        string localFileTarget;
                        string localFileSourceEncryption = "";

                        if (remoteFile.EncryptionModule != null)
                        {
                            if (string.IsNullOrWhiteSpace(m_Options.Passphrase))
                            {
                                needspass++;
                                Console.WriteLine(" - No passphrase supplied, skipping");
                                continue;
                            }

                            using (var m = ModuleHelper.GetEncryptionModule(remoteFile.EncryptionModule, m_Options.Passphrase, options))
                                localFileSourceEncryption = m.FilenameExtension;

                            localFileSource = localFileSource.Substring(0, localFileSource.Length - localFileSourceEncryption.Length - 1);
                        }

                        if (remoteFile.CompressionModule != null)
                            localFileTarget = localFileSource.Substring(0, localFileSource.Length - remoteFile.CompressionModule.Length - 1) + "." + target_compr_module;
                        else
                        {
                            Console.WriteLine(" - cannot detect compression type");
                            continue;
                        }

                        string? targetEncryptionModule = null;
                        string? targetEncryptionExtension = null;
                        if (remoteFile.EncryptionModule != null && reencrypt)
                        {
                            targetEncryptionModule = remoteFile.EncryptionModule;
                            targetEncryptionExtension = localFileSourceEncryption;
                        }
                        else if (remoteFile.EncryptionModule == null && addEncryption)
                        {
                            targetEncryptionModule = addEncryptionModule;
                            targetEncryptionExtension = addEncryptionExtension;
                        }

                        var localFileFinal = targetEncryptionModule == null ? localFileTarget : localFileTarget + "." + targetEncryptionExtension;
                        // With --reupload the files are removed once they are uploaded, so one that is left
                        // is from a run that did not finish, and may not be uploaded
                        var isLeftOver = File.Exists(localFileFinal);
                        if (isLeftOver && !reupload)
                        {
                            Console.WriteLine(" - target file already exist");
                            continue;
                        }

                        if (File.Exists(localFileSource) && localFileSource != localFileFinal)
                            File.Delete(localFileSource);

                        Console.Write(" - downloading ({0})...", Library.Utility.Utility.FormatSizeString(remoteFile.File.Size));

                        DateTime originLastWriteTime;
                        FileInfo destinationFileInfo;

                        using (var tf = new TempFile())
                        {
                            backend.GetAsync(remoteFile.File.Name, tf, CancellationToken.None).Await();
                            originLastWriteTime = new FileInfo(tf).LastWriteTime;
                            downloaded++;

                            if (isLeftOver)
                            {
                                if (remoteFile.File.Name == Path.GetFileName(localFileFinal) && HaveSameContents(tf, localFileFinal))
                                {
                                    Console.WriteLine(" already uploaded");
                                    if (remoteFile.FileType == RemoteVolumeType.Blocks && indexes.Length > 0)
                                        retainedReuploadedBlockFiles.Add(localFileFinal);
                                    else
                                        File.Delete(localFileFinal);
                                    continue;
                                }

                                File.Delete(localFileFinal);
                            }

                            if (remoteFile.EncryptionModule != null)
                            {
                                Console.Write(" decrypting ...");
                                using (var m = ModuleHelper.GetEncryptionModule(remoteFile.EncryptionModule, m_Options.Passphrase, options))
                                using (var tf2 = new TempFile())
                                {
                                    m.Decrypt(tf, tf2);
                                    File.Copy(tf2, localFileSource);
                                    File.Delete(tf2);
                                }
                            }
                            else
                                File.Copy(tf, localFileSource);

                            File.Delete(tf);
                            destinationFileInfo = new FileInfo(localFileSource);
                            destinationFileInfo.LastWriteTime = originLastWriteTime;
                        }

                        if (remoteFile.CompressionModule != null)
                        {
                            Console.Write(" recompressing ...");

                            //Recompressing from e.g. ZIP to ZIP
                            if (localFileSource == localFileTarget)
                            {
                                File.Move(localFileSource, localFileSource + ".same");
                                localFileSource = localFileSource + ".same";
                            }
                            using (var localFileSourceStream = new System.IO.FileStream(localFileSource, FileMode.Open, FileAccess.Read, FileShare.Read))
                            using (var cmOld = ModuleHelper.GetCompressionModule(remoteFile.CompressionModule, localFileSourceStream, ArchiveMode.Read, options))
                            using (var localFileTargetStream = new FileStream(localFileTarget, FileMode.Create, FileAccess.Write, FileShare.Delete))
                            using (var cmNew = ModuleHelper.GetCompressionModule(target_compr_module, localFileTargetStream, ArchiveMode.Write, options))
                                foreach (var cmfile in cmOld.ListFiles(""))
                                {
                                    string cmfileNew = cmfile;
                                    var cmFileVolume = VolumeBase.ParseFilename(cmfileNew);

                                    if (remoteFile.FileType == RemoteVolumeType.Index && cmFileVolume != null && cmFileVolume.FileType == RemoteVolumeType.Blocks)
                                    {
                                        // Correct inner filename extension to target compression type
                                        cmfileNew = cmfileNew.Replace("." + cmFileVolume.CompressionModule, "." + target_compr_module);
                                        if (!reencrypt && !string.IsNullOrWhiteSpace(cmFileVolume.EncryptionModule))
                                            cmfileNew = cmfileNew.Replace("." + cmFileVolume.EncryptionModule, "");
                                        else if (addEncryption && string.IsNullOrWhiteSpace(cmFileVolume.EncryptionModule))
                                            cmfileNew = cmfileNew + "." + addEncryptionExtension;

                                        //Because compression changes blocks file sizes - needs to be updated
                                        string textJSON;
                                        // The file was listed from the same archive
                                        using (var sourceStream = cmOld.OpenRead(cmfile)!)
                                        using (var sourceStreamReader = new StreamReader(sourceStream))
                                        {
                                            textJSON = sourceStreamReader.ReadToEnd();
                                            JToken token = JObject.Parse(textJSON);
                                            var fileInfoBlocks = new FileInfo(Path.Combine(targetfolder, cmfileNew.Replace("vol/", "")));
                                            using (var filehasher = HashFactory.CreateHasher(m_Options.FileHashAlgorithm))
                                            using (var fileStream = fileInfoBlocks.Open(FileMode.Open))
                                            {
                                                fileStream.Position = 0;
                                                token["volumehash"] = Convert.ToBase64String(filehasher.ComputeHash(fileStream));
                                                fileStream.Close();
                                            }

                                            token["volumesize"] = fileInfoBlocks.Length;
                                            textJSON = token.ToString();
                                        }

                                        using (var sourceStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(textJSON)))
                                        using (var cs = cmNew.CreateFile(cmfileNew, Library.Interface.CompressionHint.Compressible, cmOld.GetLastWriteTime(cmfile)))
                                            Library.Utility.Utility.CopyStream(sourceStream, cs);
                                    }
                                    else
                                    {
                                        // The file was listed from the same archive
                                        using (var sourceStream = cmOld.OpenRead(cmfile)!)
                                        using (var cs = cmNew.CreateFile(cmfileNew, Library.Interface.CompressionHint.Compressible, cmOld.GetLastWriteTime(cmfile)))
                                            Library.Utility.Utility.CopyStream(sourceStream, cs);
                                    }
                                }

                            File.Delete(localFileSource);
                            destinationFileInfo = new FileInfo(localFileTarget);
                            destinationFileInfo.LastWriteTime = originLastWriteTime;
                        }

                        if (targetEncryptionModule != null)
                        {
                            Console.Write(remoteFile.EncryptionModule != null ? " reencrypting ..." : " encrypting ...");
                            using (var m = ModuleHelper.GetEncryptionModule(targetEncryptionModule, reencryptPassphrase, options))
                            {
                                m.Encrypt(localFileTarget, localFileFinal);
                                File.Delete(localFileTarget);
                                localFileTarget = localFileFinal;
                            }

                            destinationFileInfo = new FileInfo(localFileTarget);
                            destinationFileInfo.LastWriteTime = originLastWriteTime;
                        }

                        if (reupload)
                        {
                            Console.Write(" reuploading ...");
                            var uploadName = new FileInfo(localFileTarget).Name;
                            backend.PutAsync(uploadName, localFileTarget, CancellationToken.None).Await();

                            // When the format is unchanged the upload overwrote the original, so deleting it would remove the new file
                            if (!string.Equals(uploadName, remoteFile.File.Name, StringComparison.Ordinal))
                                backend.DeleteAsync(remoteFile.File.Name, CancellationToken.None).Await();

                            if (remoteFile.FileType == RemoteVolumeType.Blocks && indexes.Length > 0)
                                retainedReuploadedBlockFiles.Add(localFileTarget);
                            else
                                File.Delete(localFileTarget);

                            reuploaded++;
                        }

                        Console.WriteLine(" done!");

                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine(" error: {0}", ex);
                        errors++;
                    }
                }

                if (reupload)
                {
                    var remoteverificationfileexist = rawlist.Any(x => x.Name == (m_Options.Prefix + "-verification.json"));

                    if (remoteverificationfileexist)
                    {
                        Console.WriteLine("Found verification file {0} - deleting", m_Options.Prefix + "-verification.json");
                        backend.DeleteAsync(m_Options.Prefix + "-verification.json", CancellationToken.None).Await();
                    }
                }

                foreach (var retainedFile in retainedReuploadedBlockFiles)
                    if (File.Exists(retainedFile))
                        File.Delete(retainedFile);

                if (needspass > 0 && downloaded == 0)
                {
                    Console.WriteLine("No files downloaded, try adding --passphrase to decrypt files");
                    return 100;
                }

                Console.WriteLine("Download complete, of {0} remote files, {1} were downloaded with {2} errors", remotefiles.Count(), downloaded, errors);
                if (needspass > 0)
                    Console.WriteLine("Additonally {0} remote files were skipped because of encryption, supply --passphrase to download those", needspass);

                if (errors > 0)
                {
                    Console.WriteLine("There were errors during recompress of remote backend files!");
                    return 200;
                }

                return 0;
            }
        }

        private static bool HaveSameContents(string file1, string file2)
        {
            using var stream1 = File.OpenRead(file1);
            using var stream2 = File.OpenRead(file2);
            if (stream1.Length != stream2.Length)
                return false;

            using var hasher = HashFactory.CreateHasher("SHA256");
            return hasher.ComputeHash(stream1).AsSpan().SequenceEqual(hasher.ComputeHash(stream2));
        }

        private static void RestoreOptionsFromLocalDatabaseIfAvailable(string backendUrl, Options options)
        {
            var dbpath = CLIDatabaseLocator.GetDatabasePathForCLI(backendUrl, options, false, false, false);
            if (string.IsNullOrWhiteSpace(dbpath) || !File.Exists(dbpath))
                return;

            Duplicati.Library.Main.Utility.UpdateOptionsFromDatabaseAsync(dbpath, options, "RecoveryTool Recompress", CancellationToken.None).Await();
        }
    }
}
