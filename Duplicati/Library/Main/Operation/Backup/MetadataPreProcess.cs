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
using CoCoL;
using System.Threading.Tasks;
using System.IO;
using System.Collections.Generic;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Operation.Common;
using Duplicati.Library.Utility;
using System.Threading;

namespace Duplicati.Library.Main.Operation.Backup
{
    /// <summary>
    /// This class processes paths for metadata and emits the metadata blocks for storage.
    /// Folders and symlinks in the database, and paths are forwarded to be scanned for changes
    /// </summary>
    internal static class MetadataPreProcess
    {
        private static readonly string FILELOGTAG = Logging.Log.LogTagFromType(typeof(MetadataPreProcess)) + ".FileEntry";

        public class FileEntry
        {
            // From input
            // Set when the entry is created
            public ISourceProviderEntry Entry = null!;

            // Split
            public long PathPrefixID;
            // Set when the entry is created
            public string Filename = null!;

            // From database
            public long OldId;
            public DateTime OldModified;
            public long LastFileSize;
            public string? OldMetaHash;
            public long OldMetaSize;

            // From filedata
            public DateTime LastWrite;
            public FileAttributes Attributes;

            // After processing metadata
            // Set after processing metadata
            public IMetahash MetaHashAndSize = null!;
            public bool MetadataChanged;
            public bool TimestampChanged;
        }

        /// <summary>
        /// The number of files that are looked up one by one in a folder, before the entries of all files in the folder are read
        /// </summary>
        private const int FOLDER_LOOKUP_AFTER = 8;

        /// <summary>
        /// The largest number of files in a folder whose entries are all kept in memory
        /// </summary>
        private const int FOLDER_LOOKUP_LIMIT = 100000;

        public static Task RunAsync(Channels channels, Options options, BackupDatabase database, long lastfilesetid, ITaskReader taskreader)
        {
            return AutomationExtensions.RunTask(new
            {
                Input = channels.SourcePaths.AsRead(),
                StreamBlockChannel = channels.StreamBlock.AsWrite(),
                Output = channels.ProcessedFiles.AsWrite(),
            },

            async self =>
            {
                var emptymetadata = Utility.WrapMetadata(new Dictionary<string, string?>(), options);
                var prevprefix = new KeyValuePair<string?, long>(null, -1);

                var CHECKFILETIMEONLY = options.CheckFiletimeOnly;
                var DISABLEFILETIMECHECK = options.DisableFiletimeCheck;

                // The entries of the previous backup for the files of the folder being looked at,
                // or null to ask the database for each file
                Dictionary<string, BackupDatabase.FileEntryData>? folderEntries = null;
                var folderEntriesPrefixId = -1L;
                var lookupsInFolder = 0;

                while (true)
                {
                    var entries = await self.Input.ReadAsync();

                    // We ignore the stop signal, but not the pause and terminate
                    await taskreader.ProgressRendevouzAsync().ConfigureAwait(false);

                    var processed = new List<FileEntry>(entries.Length);
                    foreach (var entry in entries)
                    {
                        var lastwrite = new DateTime(0, DateTimeKind.Utc);
                        var attributes = entry.IsFolder
                            ? FileAttributes.Directory
                            : FileAttributes.Normal;

                        try
                        {
                            lastwrite = entry.LastModificationUtc;
                        }
                        catch (Exception ex)
                        {
                            LogExceptionHelper.LogCommonWarning(ex, FILELOGTAG, "TimestampReadFailed", entry.Path, "Failed to read timestamp on \"{0}\"");
                        }

                        try
                        {
                            attributes = entry.Attributes;
                        }
                        catch (Exception ex)
                        {
                            LogExceptionHelper.LogCommonWarning(ex, FILELOGTAG, "AttributeReadFailed", entry.Path, "Failed to read attributes on \"{0}\"");

                            // Nothing of a path that went away can be stored, and looking at it again
                            // would only repeat the warning
                            if (ex.IsPathNotFoundException())
                                continue;
                        }

                        // If we only have metadata, stop here
                        if (await ProcessMetadataAsync(entry, attributes, lastwrite, options, emptymetadata, database, self.StreamBlockChannel, taskreader.ProgressToken).ConfigureAwait(false))
                        {
                            try
                            {
                                var split = Database.Local.LocalDatabase.SplitIntoPrefixAndName(entry.Path);

                                long prefixid;
                                if (string.Equals(prevprefix.Key, split.Key, StringComparison.Ordinal))
                                    prefixid = prevprefix.Value;
                                else
                                {
                                    prefixid = await database.GetOrCreatePathPrefixAsync(split.Key, taskreader.ProgressToken);
                                    prevprefix = new KeyValuePair<string?, long>(split.Key, prefixid);
                                }

                                if (CHECKFILETIMEONLY || DISABLEFILETIMECHECK)
                                {
                                    var tmp = await database.GetFileLastModifiedAsync(prefixid, split.Value, lastfilesetid, false, taskreader.ProgressToken);
                                    processed.Add(new FileEntry
                                    {
                                        OldId = tmp.Item1,
                                        Entry = entry,
                                        PathPrefixID = prefixid,
                                        Filename = split.Value,
                                        Attributes = attributes,
                                        LastWrite = lastwrite,
                                        OldModified = tmp.Item2,
                                        LastFileSize = tmp.Item3,
                                        OldMetaHash = null,
                                        OldMetaSize = -1
                                    });
                                }
                                else
                                {
                                    // Most folders are looked at file by file, so after a few files
                                    // the entries of all files in the folder are read with one query
                                    if (prefixid != folderEntriesPrefixId)
                                    {
                                        folderEntries = null;
                                        folderEntriesPrefixId = prefixid;
                                        lookupsInFolder = 0;
                                    }
                                    else if (folderEntries == null && lookupsInFolder == FOLDER_LOOKUP_AFTER)
                                    {
                                        folderEntries = await database.GetFileEntriesInPrefixAsync(prefixid, lastfilesetid, FOLDER_LOOKUP_LIMIT, taskreader.ProgressToken);
                                    }
                                    lookupsInFolder++;

                                    BackupDatabase.FileEntryData? res;
                                    if (folderEntries == null)
                                        res = await database.GetFileEntryAsync(prefixid, split.Value, lastfilesetid, taskreader.ProgressToken);
                                    else
                                        folderEntries.TryGetValue(split.Value, out res);

                                    processed.Add(new FileEntry
                                    {
                                        OldId = res == null ? -1 : res.id,
                                        Entry = entry,
                                        PathPrefixID = prefixid,
                                        Filename = split.Value,
                                        Attributes = attributes,
                                        LastWrite = lastwrite,
                                        OldModified = res == null ? new DateTime(0) : res.modified,
                                        LastFileSize = res == null ? -1 : res.filesize,
                                        OldMetaHash = res == null ? null : res.metahash,
                                        OldMetaSize = res == null ? -1 : res.metasize
                                    });
                                }
                            }
                            catch (Exception ex)
                            {
                                if (ex.IsRetiredException())
                                    continue;

                                LogExceptionHelper.LogCommonWarning(ex, FILELOGTAG, "ProcessingMetadataFailed", entry.Path);
                            }
                        }
                    }

                    if (processed.Count > 0)
                        await self.Output.WriteAsync(processed.ToArray());
                }

            });

        }

        /// <summary>
        /// Reads the target of a symlink
        /// </summary>
        /// <param name="entry">The source provider entry to read.</param>
        /// <returns>The target, or <c>null</c> if it cannot be read</returns>
        internal static string? ReadSymlinkTarget(ISourceProviderEntry entry)
        {
            try
            {
                return entry.SymlinkTarget;
            }
            catch (Exception ex)
            {
                Logging.Log.WriteExplicitMessage(FILELOGTAG, "SymlinkTargetReadFailure", ex, "Failed to read symlink target for path: {0}", entry.Path);
                return null;
            }
        }

        /// <summary>
        /// Generates the metadata that is stored for a symlink
        /// </summary>
        /// <param name="entry">The source provider entry of the symlink.</param>
        /// <param name="attributes">The file attributes of the entry.</param>
        /// <param name="symlinkTarget">The target of the symlink.</param>
        /// <param name="options">The options for the backup operation.</param>
        /// <param name="cancellationToken">The cancellation token to use for the operation.</param>
        /// <returns>The metadata</returns>
        internal static async Task<Dictionary<string, string?>> GenerateSymlinkMetadataAsync(ISourceProviderEntry entry, FileAttributes attributes, string symlinkTarget, Options options, CancellationToken cancellationToken)
        {
            var metadata = await MetadataGenerator.GenerateMetadataUnlessAbortedAsync(entry, attributes, options, cancellationToken).ConfigureAwait(false);

            if (!metadata.ContainsKey("CoreSymlinkTarget"))
                metadata["CoreSymlinkTarget"] = symlinkTarget;

            // A junction and a symbolic link to a folder both have a target, but
            // they are different kinds of link, so the kind is kept to make the
            // same kind again on restore
            if (OperatingSystem.IsWindows() && !metadata.ContainsKey("CoreSymlinkType") && new Duplicati.Library.Common.IO.SystemIOWindows().IsJunction(entry.Path))
                metadata["CoreSymlinkType"] = "junction";

            return metadata;
        }

        /// <summary>
        /// Processes the metadata for the given path.
        /// </summary>
        /// <param name="entry">The source provider entry to process.</param>
        /// <param name="attributes">The file attributes of the entry.</param>
        /// <param name="lastwrite">The last write timestamp of the entry.</param>
        /// <param name="options">The options for the backup operation.</param>
        /// <param name="emptymetadata">An empty metadata object to use if no metadata is generated.</param>
        /// <param name="database">The backup database to use for storing metadata.</param>
        /// <param name="streamblockchannel">The channel to write stream blocks to.</param>
        /// <param name="cancellationToken">The cancellation token to use for the operation.</param>
        /// <returns><c>True</c> if the path should be submitted to more analysis, <c>false</c> if there is nothing else to do</returns>
        internal static async Task<bool> ProcessMetadataAsync(ISourceProviderEntry entry, FileAttributes attributes, DateTime lastwrite, Options options, IMetahash emptymetadata, BackupDatabase database, IWriteChannel<StreamBlock> streamblockchannel, CancellationToken cancellationToken)
        {
            // A path that went away after its folder was listed is still passed on, as the checks
            // during the listing only warn. Looking at it again fails in the same way, and nothing
            // of it can be stored, so it is left out and the backup goes on
            bool isSymlink;
            try
            {
                isSymlink = entry.IsSymlink;
            }
            catch (Exception ex)
            {
                LogExceptionHelper.LogCommonWarning(ex, FILELOGTAG, "SymlinkCheckFailed", entry.Path, "Failed to examine \"{0}\"");
                return false;
            }

            if (isSymlink)
            {
                // Not all reparse points are symlinks.
                // For example, on Windows 10 Fall Creator's Update, the OneDrive folder (and all subfolders)
                // are reparse points, which allows the folder to hook into the OneDrive service and download things on-demand.
                // If we can't find a symlink target for the current path, we won't treat it as a symlink.
                var symlinkTarget = ReadSymlinkTarget(entry);

                if (!string.IsNullOrWhiteSpace(symlinkTarget))
                {
                    if (options.SymlinkPolicy == Options.SymlinkStrategy.Ignore)
                    {
                        Logging.Log.WriteVerboseMessage(FILELOGTAG, "IgnoreSymlink", "Ignoring symlink {0}", entry.Path);
                        return false;
                    }

                    if (options.SymlinkPolicy == Options.SymlinkStrategy.Store)
                    {
                        var metadata = await GenerateSymlinkMetadataAsync(entry, attributes, symlinkTarget, options, cancellationToken).ConfigureAwait(false);

                        var metahash = Utility.WrapMetadata(metadata, options);
                        await AddSymlinkToOutputAsync(entry.Path, DateTime.UtcNow, metahash, database, streamblockchannel, cancellationToken).ConfigureAwait(false);

                        Logging.Log.WriteVerboseMessage(FILELOGTAG, "StoreSymlink", "Stored symlink {0}", entry.Path);
                        // Don't process further
                        return false;
                    }
                }
                else
                {
                    Logging.Log.WriteVerboseMessage(FILELOGTAG, "FollowingEmptySymlink", "Treating empty symlink as regular path {0}", entry.Path);
                }
            }

            // An app execution alias has nothing to store, and opening it fails
            if (OperatingSystem.IsWindows() && (attributes & FileAttributes.ReparsePoint) != 0 && new Duplicati.Library.Common.IO.SystemIOWindows().IsAppExecutionAlias(entry.Path))
            {
                Logging.Log.WriteVerboseMessage(FILELOGTAG, "IgnoreAppExecutionAlias", "Ignoring app execution alias {0}", entry.Path);
                return false;
            }

            if ((attributes & FileAttributes.Directory) == FileAttributes.Directory)
            {
                IMetahash metahash;

                if (!options.SkipMetadata)
                {
                    metahash = Utility.WrapMetadata(await MetadataGenerator.GenerateMetadataUnlessAbortedAsync(entry, attributes, options, cancellationToken), options);
                }
                else
                {
                    metahash = emptymetadata;
                }

                Logging.Log.WriteVerboseMessage(FILELOGTAG, "AddDirectory", "Adding directory {0}", entry.Path);
                await AddFolderToOutputAsync(entry.Path, lastwrite, metahash, database, streamblockchannel, cancellationToken).ConfigureAwait(false);
                return false;
            }

            // Regular file, keep going
            return true;
        }

        /// <summary>
        /// Adds metadata to output, and returns the metadataset ID
        /// </summary>
        /// <param name="path">The path for which metadata is processed.</param>
        /// <param name="meta">The metadata entry.</param>
        /// <param name="database">The database connection.</param>
        /// <param name="streamblockchannel">The channel to write streams to.</param>
        /// <param name="cancellationToken">The cancellation token to use.</param>
        /// <returns>A task that when awaited returns a tuple with the first value indicating if the metadata set was added, and the second value being the metadata ID.</returns>
        internal static async Task<(bool, long)> AddMetadataToOutputAsync(string path, IMetahash meta, BackupDatabase database, IWriteChannel<StreamBlock> streamblockchannel, CancellationToken cancellationToken)
        {
            StreamProcessResult res;
            using (var ms = new MemoryStream(meta.Blob))
                res = await StreamBlock.ProcessStreamAsync(streamblockchannel, path, ms, true, CompressionHint.Default);

            return await database.AddMetadatasetAsync(res.Streamhash, res.Streamlength, res.Blocksetid, meta, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a file to the output,
        /// </summary>
        /// <param name="filename">The name of the file to record</param>
        /// <param name="lastModified">The value of the lastModified timestamp</param>
        /// <param name="meta">The metadata to record</param>
        /// <param name="database">The database to use</param>
        /// <param name="streamblockchannel">The channel to write blocks to</param>
        /// <param name="cancellationToken">The cancellation token to use</param>
        /// <returns>A task that completes when the file has been added to the output.</returns>
        private static async Task AddFolderToOutputAsync(string filename, DateTime lastModified, IMetahash meta, BackupDatabase database, IWriteChannel<StreamBlock> streamblockchannel, CancellationToken cancellationToken)
        {
            var metadataid = await AddMetadataToOutputAsync(filename, meta, database, streamblockchannel, cancellationToken).ConfigureAwait(false);
            await database.AddDirectoryEntryAsync(filename, metadataid.Item2, lastModified, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a file to the output,
        /// </summary>
        /// <param name="filename">The name of the file to record</param>
        /// <param name="lastModified">The value of the lastModified timestamp</param>
        /// <param name="meta">The metadata ti record</param>
        /// <param name="database">The database to use</param>
        /// <param name="streamblockchannel">The channel to write blocks to</param>
        /// <param name="cancellationToken">The cancellation token to use</param>
        /// <returns>A task that completes when the file has been added to the output.</returns>
        private static async Task AddSymlinkToOutputAsync(string filename, DateTime lastModified, IMetahash meta, BackupDatabase database, IWriteChannel<StreamBlock> streamblockchannel, CancellationToken cancellationToken)
        {
            var metadataid = await AddMetadataToOutputAsync(filename, meta, database, streamblockchannel, cancellationToken).ConfigureAwait(false);
            await database.AddSymlinkEntryAsync(filename, metadataid.Item2, lastModified, cancellationToken).ConfigureAwait(false);
        }

    }
}

