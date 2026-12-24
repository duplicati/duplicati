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
        /// Limits the entries of a version to those the source paths and the filter cover, and leaves
        /// out what could not be read in the source, as it is not known whether it still exists
        /// </summary>
        /// <param name="filter">The filter of the backup</param>
        /// <param name="roots">The source paths</param>
        /// <param name="unreadable">The paths that could not be read</param>
        /// <param name="seenFolders">The folders that were found in the source, also if their content could not be read</param>
        private sealed class VersionFilter(IFilter? filter, IReadOnlyList<string> roots, IReadOnlyList<string> unreadable, IReadOnlySet<string> seenFolders) : IFilter
        {
            public bool Empty => false;

            public bool Matches(string entry, out bool result, out IFilter? match)
            {
                result = roots.Any(x => IsAtOrBelow(entry, x))
                    && (seenFolders.Contains(entry) || !unreadable.Any(x => IsAtOrBelow(entry, x)))
                    && FilterExpression.Matches(filter, entry);
                match = this;
                return true;
            }

            public string GetFilterHash() => throw new NotSupportedException();

            private static bool IsAtOrBelow(string path, string root)
                => path.Equals(root, Library.Utility.Utility.ClientFilenameStringComparison)
                    || path.StartsWith(Util.AppendDirSeparator(root), Library.Utility.Utility.ClientFilenameStringComparison);
        }

        /// <summary>
        /// Finds the source paths that no longer exist, so their content is reported as deleted
        /// </summary>
        /// <param name="inputsources">The source paths, as given to the backup</param>
        /// <returns>The full paths of the missing sources</returns>
        public static List<string> FindMissingSources(IEnumerable<string> inputsources)
        {
            var missing = new List<string>();
            foreach (var source in inputsources)
            {
                // Only a source that names one local path can be told to be missing
                if (source.StartsWith('@')
                    || SourceProviders.SourceProviderModules.BuiltInPrefixSourceProviderModules.Any(m => m.MatchesSource(source))
                    || (OperatingSystem.IsWindows() && (source.StartsWith("*:", StringComparison.Ordinal) || source.StartsWith("?:", StringComparison.Ordinal) || source.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))))
                    continue;

                var path = Path.GetFullPath(Util.ExpandBareDriveRoot(source));
                try
                {
                    File.GetAttributes(path);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    missing.Add(path);
                }
                catch (Exception ex)
                {
                    // It may still exist, and the expansion of the sources has warned about it
                    Logging.Log.WriteVerboseMessage(LOGTAG, "SourceNotAccessible", ex, "Failed to check if the source exists: {0}", path);
                }
            }

            return missing;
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

            var roots = sources
                .Select(x => Common.SourceProviderFactory.ParseRemoteSource(x) is { } remote ? Common.SourceProviderFactory.NormalizeMountpoint(remote.Mountpoint) : x)
                .Concat(missingSources)
                .ToList();

            // Paths that cannot be read are recorded by the enumeration and by this handler
            var failedPaths = Backup.FailedPathRecorder.Start(int.MaxValue);
            var seenFolders = new HashSet<string>(Library.Utility.Utility.ClientFilenameStringComparer);
            var compareTime = DateTime.Now;

            await using var storageKeeper = await db.CreateStorageHelperAsync(token).ConfigureAwait(false);
            using (var hasher = HashFactory.CreateHasher(hashAlgorithm))
            // Without any source left there is nothing to enumerate, and all of the version is reported as deleted
            using (var provider = sources.Length == 0
                ? Library.SourceProvider.Combiner.Combine([])
                : await Common.SourceProviderFactory.GetSourceProviderAsync(sources, m_options, token).ConfigureAwait(false))
            {
                var context = new CompareContext(db, storageKeeper, filesetId, new VersionFilter(filter, roots, [], seenFolders), hasher, seenFolders);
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
                            await CompareEntryAsync(context, await self.Source.ReadAsync().ConfigureAwait(false), token).ConfigureAwait(false);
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
                .AddFromDbAsync(filesetId, false, new VersionFilter(filter, roots, unreadable, seenFolders), token)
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
        private sealed record CompareContext(LocalListChangesDatabase Db, LocalListChangesDatabase.IStorageHelper Storage, long FilesetId, IFilter VersionFilter, System.Security.Cryptography.HashAlgorithm Hasher, HashSet<string> SeenFolders);

        /// <summary>
        /// Compares one entry of the source with the same path in the version, and records its current state
        /// </summary>
        private async Task CompareEntryAsync(CompareContext context, ISourceProviderEntry entry, CancellationToken token)
        {
            var path = entry.Path;
            var old = await context.Db.FindEntryAsync(context.FilesetId, path, token).ConfigureAwait(false);

            Task AddCurrentAsync(ListChangesElementType type, string? fileHash, string metaHash, long size)
                => context.Storage.AddElementAsync(path, fileHash, metaHash, size, type, true, false, token);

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

            var symlinkTarget = entry.IsSymlink ? Backup.MetadataPreProcess.ReadSymlinkTarget(entry) : null;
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
                context.SeenFolders.Add(path);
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
