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
using System.Threading;
using System.Threading.Tasks;
using CoCoL;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Main.Operation
{
    /// <summary>
    /// Compares a backup version with the current content of the source, so it can be seen
    /// what a restore would bring back. Nothing is written to the backup or the source.
    /// </summary>
    internal class CompareSourceHandler
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<CompareSourceHandler>();

        /// <summary>
        /// The size recorded for folders and symlinks, as in <see cref="LocalListChangesDatabase"/>
        /// </summary>
        private const long NO_SIZE = -1;

        private readonly Options m_options;
        private readonly ListChangesResults m_result;

        public CompareSourceHandler(Options options, ListChangesResults result)
        {
            m_options = options;
            m_result = result;
        }

        /// <summary>
        /// A set of paths that can tell if a path is one of them, or is inside one of them
        /// </summary>
        private sealed class PathSet
        {
            private readonly HashSet<string> m_paths = new(Library.Utility.Utility.ClientFilenameStringComparer);

            public PathSet(IEnumerable<string> paths)
            {
                foreach (var path in paths)
                    m_paths.Add(WithoutDirSeparator(path));
            }

            private static string WithoutDirSeparator(string path)
                => path.EndsWith(Util.DirectorySeparatorString, StringComparison.Ordinal) ? path[..^1] : path;

            /// <summary>
            /// Checks if the path is at or below one of the paths in the set
            /// </summary>
            /// <param name="path">The path to check</param>
            /// <returns><c>true</c> if the set has the path or a folder above it</returns>
            public bool Covers(string path)
            {
                if (m_paths.Count == 0)
                    return false;

                // The path and each folder above it are looked up, so the cost does not grow with the set
                var lookup = m_paths.GetAlternateLookup<ReadOnlySpan<char>>();
                var current = WithoutDirSeparator(path).AsSpan();
                while (true)
                {
                    if (lookup.Contains(current))
                        return true;

                    var ix = current.LastIndexOf(Path.DirectorySeparatorChar);
                    if (ix < 0)
                        return false;
                    current = current[..ix];
                }
            }
        }

        /// <summary>
        /// The paths that failed so far, while the source is still being enumerated
        /// </summary>
        /// <param name="recorder">The recorder of the failed paths</param>
        private sealed class FailedPaths(Backup.FailedPathRecorder recorder)
        {
            private int m_count;
            private PathSet m_paths = new([]);

            /// <summary>
            /// Checks if the path, or a folder above it, has failed
            /// </summary>
            /// <param name="path">The path to check</param>
            /// <returns><c>true</c> if the path is at or below a failed path</returns>
            public bool Covers(string path)
            {
                // Paths are only added, so the set is current as long as the count is the same
                var count = recorder.Count;
                if (count != m_count)
                {
                    m_paths = new PathSet(recorder.GetPaths());
                    m_count = count;
                }

                return m_paths.Covers(path);
            }
        }

        /// <summary>
        /// Limits the entries of a version to those the source paths and the filter cover, and leaves
        /// out what could not be read in the source, as it is not known whether it still exists
        /// </summary>
        /// <param name="filter">The filter of the backup</param>
        /// <param name="roots">The source paths</param>
        /// <param name="unreadable">The paths that could not be read</param>
        /// <param name="compared">The paths that were found in the source although they, or a folder above them, could not be fully read. They have a current state to compare with.</param>
        private sealed class VersionFilter(IFilter? filter, PathSet roots, PathSet unreadable, IReadOnlySet<string> compared) : IFilter
        {
            public bool Empty => false;

            public bool Matches(string entry, out bool result, out IFilter? match)
            {
                result = roots.Covers(entry)
                    && (!unreadable.Covers(entry) || compared.Contains(entry))
                    && FilterExpression.Matches(filter, entry);
                match = this;
                return true;
            }

            public string GetFilterHash() => throw new NotSupportedException();
        }

        /// <summary>
        /// Runs the comparison
        /// </summary>
        /// <param name="sources">The source paths, as given to the backup</param>
        /// <param name="missingSources">The source paths that no longer exist</param>
        /// <param name="filter">The filter of the backup</param>
        /// <param name="callback">A callback for the result</param>
        public async Task RunAsync(string[] sources, IEnumerable<string> missingSources, IFilter? filter, Action<IListChangesResults, IEnumerable<Tuple<ListChangesChangeType, ListChangesElementType, string>>>? callback)
        {
            var token = m_result.TaskControl.ProgressToken;

            if (m_options.NoLocalDb || string.IsNullOrWhiteSpace(m_options.Dbpath) || !File.Exists(m_options.Dbpath))
                throw new UserInformationException("The comparison with the source needs the local database. Run the repair command to recreate it.", "CompareSourceNeedsDatabase");

            await using var db = await LocalListChangesDatabase.CreateAsync(m_options.Dbpath, null, token).ConfigureAwait(false);

            var versions = await db.FilesetTimesAsync(token).ToListAsync(token).ConfigureAwait(false);
            if (versions.Count == 0)
                throw new UserInformationException("There are no backups to compare the source with", "NoBackupsToCompareSource");
            var filesetId = await db.GetFilesetIDsAsync(m_options.Time, m_options.Version, false, token).FirstAsync(token).ConfigureAwait(false);
            var versionIndex = versions.FindIndex(x => x.Key == filesetId);

            // The hashes in the database were made with the algorithm the backup was made with
            var dbOptions = await db.GetDbOptionsAsync(token).ConfigureAwait(false);
            if (!dbOptions.TryGetValue("filehash", out var hashAlgorithm) || string.IsNullOrWhiteSpace(hashAlgorithm))
                hashAlgorithm = m_options.FileHashAlgorithm;

            var roots = new PathSet(sources
                .Select(x => Common.SourceProviderFactory.ParseRemoteSource(x) is { } remote ? Common.SourceProviderFactory.NormalizeMountpoint(remote.Mountpoint) : x)
                .Concat(missingSources));

            // Paths that cannot be read are recorded by the enumeration and by this handler
            var failedPaths = Backup.FailedPathRecorder.Start(int.MaxValue);
            // A failed path is left out of the version, as its state in the source is not known.
            // Some failures still leave a state to compare with: a folder is found before it fails
            // to be listed, and an entry is still enumerated when only its attributes cannot be read.
            // Leaving such an entry out of the version would report it as added.
            var compared = new HashSet<string>(Library.Utility.Utility.ClientFilenameStringComparer);
            var compareTime = DateTime.Now;

            await using var storageKeeper = await db.CreateStorageHelperAsync(token).ConfigureAwait(false);
            await using var entryFinder = await db.CreateEntryFinderAsync(filesetId, token).ConfigureAwait(false);
            using (var hasher = HashFactory.CreateHasher(hashAlgorithm))
            // Without any source left there is nothing to enumerate, and all of the version is reported as deleted
            using (var provider = sources.Length == 0
                ? Library.SourceProvider.Combiner.Combine([])
                : await Common.SourceProviderFactory.GetSourceProviderAsync(sources, m_options, token).ConfigureAwait(false))
            {
                var context = new CompareContext(entryFinder, storageKeeper, new VersionFilter(filter, roots, new PathSet([]), compared), hasher, new FailedPaths(failedPaths), compared);
                Backup.Channels channels = new();
                var enumeration = Backup.FileEnumerationProcess.RunAsync(channels, provider, null,
                    m_options.FileAttributeFilter, filter ?? new FilterExpression(), m_options.SymlinkPolicy,
                    m_options.HardlinkPolicy, m_options.DisableBackupExclusionXattr, m_options.ExcludeEmptyFolders, null, m_options.IgnoreFilenames, m_options.ExclusionFileName,
                    BackupHandler.GetBlacklistedPaths(m_options, sources), null, null, m_result.TaskControl, null, token);

                var compare = AutomationExtensions.RunTask(
                    new { Source = channels.SourcePaths.AsRead() },
                    async self =>
                    {
                        while (await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                            foreach (var entry in await self.Source.ReadAsync().ConfigureAwait(false))
                                await CompareEntryAsync(context, entry, token).ConfigureAwait(false);
                    });

                await Task.WhenAll(enumeration, compare).ConfigureAwait(false);
            }

            // Without all of the source, everything not seen yet would be reported as deleted
            if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                return;

            var unreadable = failedPaths.GetPaths();
            if (unreadable.Count > 0)
                Logging.Log.WriteWarningMessage(LOGTAG, "SourceNotFullyCompared", null, "{0} path(s) in the source could not be read, and are left out of the comparison", unreadable.Count);

            await storageKeeper
                .AddFromDbAsync(filesetId, false, new VersionFilter(filter, roots, new PathSet(unreadable), compared), token)
                .ConfigureAwait(false);

            var changes = await storageKeeper.CreateChangeCountReportAsync(token).ConfigureAwait(false);
            var sizes = await storageKeeper.CreateChangeSizeReportAsync(token).ConfigureAwait(false);
            var details = await storageKeeper.CreateChangedFileReportAsync(token).ToArrayAsync(token).ConfigureAwait(false);

            m_result.SetResult(
                versions[versionIndex].Value, versionIndex, compareTime, -1,
                changes.AddedFolders, changes.AddedSymlinks, changes.AddedFiles,
                changes.DeletedFolders, changes.DeletedSymlinks, changes.DeletedFiles,
                changes.ModifiedFolders, changes.ModifiedSymlinks, changes.ModifiedFiles,
                sizes.AddedSize, sizes.DeletedSize, sizes.PreviousSize, sizes.CurrentSize,
                details
            );

            callback?.Invoke(m_result, details);
        }

        /// <summary>
        /// The parts of the comparison that stay the same for all entries
        /// </summary>
        private sealed record CompareContext(LocalListChangesDatabase.EntryFinder Finder, LocalListChangesDatabase.IStorageHelper Storage, IFilter VersionFilter, System.Security.Cryptography.HashAlgorithm Hasher, FailedPaths FailedPaths, HashSet<string> Compared);

        /// <summary>
        /// Compares one entry of the source with the same path in the version, and records its current state
        /// </summary>
        private async Task CompareEntryAsync(CompareContext context, ISourceProviderEntry entry, CancellationToken token)
        {
            var path = entry.Path;
            var old = await context.Finder.FindAsync(path, token).ConfigureAwait(false);

            async Task AddCurrentAsync(ListChangesElementType type, string? fileHash, string metaHash, long size)
            {
                await context.Storage.AddElementAsync(path, fileHash, metaHash, size, type, true, false, token).ConfigureAwait(false);

                // A folder is found before its content is listed, so it can still fail after this
                if (type == ListChangesElementType.Folder || context.FailedPaths.Covers(path))
                    context.Compared.Add(path);
            }

            // The entry counts as it is in the version, so it is not reported as changed or deleted
            async Task AddUnchangedAsync()
            {
                if (old != null)
                    await AddCurrentAsync(old.Type, old.FileHash, old.MetaHash, old.Size).ConfigureAwait(false);
            }

            // The enumeration can keep an entry that the filter alone leaves out, such as a source folder
            if (old != null && !FilterExpression.Matches(context.VersionFilter, path))
                await context.Storage.AddElementAsync(path, old.FileHash, old.MetaHash, old.Size, old.Type, false, false, token).ConfigureAwait(false);

            var attributes = entry.IsFolder ? FileAttributes.Directory : FileAttributes.Normal;
            try { attributes = entry.Attributes; }
            catch (Exception ex) { Logging.Log.WriteVerboseMessage(LOGTAG, "FailedAttributeRead", "Failed to read attributes from {0}: {1}", path, ex.Message); }

            // As in the backup, a path that cannot be examined is left out, such as one that went away
            string? symlinkTarget;
            try
            {
                symlinkTarget = entry.IsSymlink ? Backup.MetadataPreProcess.ReadSymlinkTarget(entry) : null;
            }
            catch (Exception ex)
            {
                Backup.LogExceptionHelper.LogCommonWarning(ex, LOGTAG, "SymlinkCheckFailed", path, "Failed to examine \"{0}\"");
                return;
            }

            if (!string.IsNullOrWhiteSpace(symlinkTarget))
            {
                if (m_options.SymlinkPolicy == Options.SymlinkStrategy.Ignore)
                    return;

                if (m_options.SymlinkPolicy == Options.SymlinkStrategy.Store)
                {
                    var metadata = await Backup.MetadataPreProcess.GenerateSymlinkMetadataAsync(entry, attributes, symlinkTarget, m_options, token).ConfigureAwait(false);
                    await AddCurrentAsync(ListChangesElementType.Symlink, null, Utility.WrapMetadata(metadata, m_options).FileHash, NO_SIZE).ConfigureAwait(false);
                    return;
                }
            }

            if (OperatingSystem.IsWindows() && (attributes & FileAttributes.ReparsePoint) != 0 && new SystemIOWindows().IsAppExecutionAlias(path))
                return;

            // The time of a folder changes with each file in it, so only its existence is compared
            if ((attributes & FileAttributes.Directory) == FileAttributes.Directory)
            {
                await AddCurrentAsync(ListChangesElementType.Folder, null, old?.MetaHash ?? string.Empty, NO_SIZE).ConfigureAwait(false);
                return;
            }

            long size = -1;
            try { size = entry.Size; }
            catch (Exception ex) { Logging.Log.WriteVerboseMessage(LOGTAG, "SizeReadFailed", "Failed to read length of file {0}: {1}", path, ex.Message); }

            var lastWrite = new DateTime(0, DateTimeKind.Utc);
            try { lastWrite = entry.LastModificationUtc; }
            catch (Exception ex) { Logging.Log.WriteVerboseMessage(LOGTAG, "TimestampReadFailed", "Failed to read timestamp of file {0}: {1}", path, ex.Message); }

            // The entries of a sequential source are parts of one stream, and cannot be read on their own
            if (entry is ISequentialSourceProviderEntry)
            {
                Logging.Log.WriteVerboseMessage(LOGTAG, "SequentialEntryNotCompared", "Not comparing {0}, as it is a part of a stream", path);
                await AddUnchangedAsync().ConfigureAwait(false);
                return;
            }

            if (IsSkippedByBackup(size, lastWrite))
            {
                Logging.Log.WriteVerboseMessage(LOGTAG, "SkippedByBackup", "Not comparing {0}, as the backup would skip it due to its size or time", path);
                await AddUnchangedAsync().ConfigureAwait(false);
                return;
            }

            // As the backup does, the same time and size mean that the file is not changed
            var checkContent = m_options.DisableFiletimeCheck || m_options.DisableFiletimeCheckFor.Matches(path, out _, out _);
            if (!checkContent && old is { Type: ListChangesElementType.File } && size >= 0 && old.Size == size && lastWrite.Ticks != 0 && old.LastModified == lastWrite)
            {
                await AddUnchangedAsync().ConfigureAwait(false);
                return;
            }

            // The content of a new file has nothing to be compared with
            if (old is not { Type: ListChangesElementType.File })
            {
                await AddCurrentAsync(ListChangesElementType.File, string.Empty, string.Empty, Math.Max(0, size)).ConfigureAwait(false);
                return;
            }

            // A file with another size has another content
            if (size >= 0 && old.Size != size)
            {
                await AddCurrentAsync(ListChangesElementType.File, string.Empty, old.MetaHash, size).ConfigureAwait(false);
                return;
            }

            try
            {
                await using var stream = await entry.OpenRead(token).ConfigureAwait(false);
                var hash = Convert.ToBase64String(await context.Hasher.ComputeHashAsync(stream, token).ConfigureAwait(false));
                await AddCurrentAsync(ListChangesElementType.File, hash, old.MetaHash, size >= 0 ? size : old.Size).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Backup.LogExceptionHelper.LogCommonWarning(ex, LOGTAG, "FileCompareFailed", path);
            }
        }

        /// <summary>
        /// Checks if the options of the backup leave out a file because of its size or modification time
        /// </summary>
        private bool IsSkippedByBackup(long size, DateTime lastWrite)
        {
            var largerThan = m_options.SkipFilesLargerThan;
            if (largerThan != 0 && largerThan != long.MaxValue && size > largerThan)
                return true;
            if (m_options.SkipFilesSmallerThan > 0 && size >= 0 && size < m_options.SkipFilesSmallerThan)
                return true;

            return lastWrite.Ticks != 0
                && ((m_options.SkipFilesModifiedBefore is { } before && lastWrite < before)
                    || (m_options.SkipFilesModifiedAfter is { } after && lastWrite > after));
        }
    }
}
