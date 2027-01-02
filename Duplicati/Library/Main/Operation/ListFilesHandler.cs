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

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Database;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.Utility;
using Duplicati.Library.Common.IO;

namespace Duplicati.Library.Main.Operation
{
    internal class ListFilesHandler
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<ListFilesHandler>();

        private readonly Options m_options;
        private readonly ListResults m_result;

        public ListFilesHandler(Options options, ListResults result)
        {
            m_options = options;
            m_result = result;
        }

        /// <summary>
        /// Sets the result, keeping only the files that are not on this machine when asked to (#2669)
        /// </summary>
        /// <param name="filesets">The listed versions</param>
        /// <param name="files">The listed files, or null</param>
        private void SetResult(IEnumerable<IListResultFileset> filesets, IEnumerable<IListResultFile>? files)
            => m_result.SetResult(filesets, OnlyMissingFromSource(files));

        /// <summary>
        /// Keeps the files that are not at their path on this machine now, with
        /// <c>--list-missing-from-source</c>. Folders are left out, as the files in them show them.
        /// A list of a folder's contents or of the common prefix is not changed, as it lists folders.
        /// </summary>
        /// <param name="files">The listed files, or null</param>
        /// <returns>The files to list</returns>
        private IEnumerable<IListResultFile>? OnlyMissingFromSource(IEnumerable<IListResultFile>? files)
        {
            if (files == null || !m_options.ListMissingFromSource || m_options.ListFolderContents || m_options.ListPrefixOnly)
                return files;

            return files
                .Where(f => !f.Path.EndsWith(System.IO.Path.DirectorySeparatorChar) && !f.Path.EndsWith(System.IO.Path.AltDirectorySeparatorChar))
                .Where(f => !Library.Common.IO.SystemIO.IO_OS.FileExists(new PathString(f.Path)))
                .ToArray();
        }

        public async Task RunAsync(IBackendManager backendManager, IEnumerable<string>? filterstrings, IFilter? compositefilter)
        {
            var cancellationToken = m_result.TaskControl.ProgressToken;
            var parsedfilter = new FilterExpression(filterstrings);
            var filter = JoinedFilterExpression.Join(parsedfilter, compositefilter);
            var simpleList = !((filter is FilterExpression expression && expression.Type == FilterType.Simple) || m_options.AllVersions);

            //Use a speedy local query
            if (!m_options.NoLocalDb && System.IO.File.Exists(m_options.Dbpath))
                await using (var db = await LocalListDatabase.CreateAsync(m_options.Dbpath, null, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                {
                    await using var filesets = await db.SelectFileSetsAsync(m_options.Time, m_options.Version, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                    if (!filter.Empty)
                    {
                        if (simpleList || (m_options.ListFolderContents && !m_options.AllVersions))
                        {
                            await filesets
                                .TakeFirstAsync(m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false);
                        }
                    }

                    IAsyncEnumerable<LocalListDatabase.IFileversion>? files;
                    if (m_options.ListFolderContents)
                    {
                        files = filesets.SelectFolderContentsAsync(filter, m_result.TaskControl.ProgressToken);
                    }
                    else if (m_options.ListPrefixOnly)
                    {
                        files = filesets.GetLargestPrefixAsync(filter, m_result.TaskControl.ProgressToken);
                    }
                    else if (filter.Empty)
                    {
                        files = null;
                    }
                    else
                    {
                        files = filesets.SelectFilesAsync(filter, m_result.TaskControl.ProgressToken);
                    }

                    if (m_options.ListSetsOnly)
                    {
                        SetResult(
                            await filesets
                                .QuickSetsAsync(m_result.TaskControl.ProgressToken)
                                .Select(x => new ListResultFileset(x.Version, x.IsFullBackup, x.Time, x.FileCount, x.FileSizes, x.Label, x.SkippedPaths, x.IncompletePaths))
                                .ToArrayAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false),
                            null
                        );
                    }
                    else
                    {
                        SetResult(
                            await filesets
                                .SetsAsync(m_result.TaskControl.ProgressToken)
                                .Select(x => new ListResultFileset(x.Version, x.IsFullBackup, x.Time, x.FileCount, x.FileSizes, x.Label, x.SkippedPaths, x.IncompletePaths))
                                .ToArrayAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                                .ConfigureAwait(false),
                            files == null
                                ? null
                                :
                                await files.Select(async n =>
                                    new ListResultFile(
                                        n.Path ?? throw new System.Exception("Unexpected null value for path"),
                                        await n
                                            .SizesAsync(m_result.TaskControl.ProgressToken)
                                            .ToArrayAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                                            .ConfigureAwait(false)
                                    )
                                )
                                    .Select(x => x.Result)
                                    .Cast<IListResultFile>()
                                    .ToArrayAsync(cancellationToken: m_result.TaskControl.ProgressToken)
                                    .ConfigureAwait(false)
                        );
                    }

                    return;
                }

            Logging.Log.WriteInformationMessage(LOGTAG, "NoLocalDatabase", "No local database, accessing remote store");

            //TODO: Add prefix and foldercontents
            if (m_options.ListFolderContents)
                throw new UserInformationException("Listing folder contents is not supported without a local database, consider using the \"repair\" option to rebuild the database.", "FolderContentListingRequiresLocalDatabase");
            else if (m_options.ListPrefixOnly)
                throw new UserInformationException("Listing prefixes is not supported without a local database, consider using the \"repair\" option to rebuild the database.", "PrefixListingRequiresLocalDatabase");

            // Otherwise, grab info from remote location
            using (var tmpdb = new TempFile())
            await using (var db = await LocalDatabase.CreateLocalDatabaseAsync(tmpdb, "List", true, null, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
            {
                var filteredList = ParseAndFilterFilesets(await backendManager.ListAsync(null, cancellationToken).ConfigureAwait(false), m_options);
                if (filteredList.Count == 0)
                    throw new UserInformationException("No filesets found on remote target", "EmptyRemoteFolder");

                var numberSeq = await CreateResultSequenceAsync(filteredList, backendManager, m_options, cancellationToken)
                    .ConfigureAwait(false);
                if (filter.Empty)
                {
                    SetResult(numberSeq, null);
                    m_result.EncryptedFiles = filteredList.Any(x => !string.IsNullOrWhiteSpace(x.Value.EncryptionModule));
                    return;
                }

                var firstEntry = filteredList[0].Value;
                filteredList.RemoveAt(0);
                Dictionary<string, List<long>> res;

                if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                    return;

                // Parsed from a listed file, so the file is set
                using (var tmpfile = await backendManager.GetAsync(firstEntry.File!.Name, null, firstEntry.File!.Size, allowParityRepair: true, cancellationToken).ConfigureAwait(false))
                {
                    VolumeReaderBase.UpdateOptionsFromManifest(RestoreHandler.GetCompressionModule(firstEntry.File.Name), tmpfile, m_options, firstEntry.File.Name);
                    using (var rd = new FilesetVolumeReader(RestoreHandler.GetCompressionModule(firstEntry.File.Name), tmpfile, m_options, firstEntry.File.Name))
                        if (simpleList)
                        {
                            SetResult(
                                numberSeq.Take(1),
                                (from n in rd.Files
                                 where Library.Utility.FilterExpression.Matches(filter, n.Path)
                                 orderby n.Path
                                 select new ListResultFile(n.Path, new long[] { n.Size }))
                                      .ToArray()
                            );

                            return;
                        }
                        else
                        {
                            res = rd.Files
                                  .Where(x => Library.Utility.FilterExpression.Matches(filter, x.Path))
                                  .ToDictionary(
                                        x => x.Path,
                                        y =>
                                        {
                                            var lst = new List<long>();
                                            lst.Add(y.Size);
                                            return lst;
                                        },
                                        // The paths are told apart by their exact casing, as in the database
                                        System.StringComparer.Ordinal
                                  );
                        }
                }

                long flindex = 1;
                // Parsed from a listed file, so the file is set
                var filteredListMap = filteredList.ToDictionary(x => x.Value.File!.Name, x => x.Value);
                await foreach (var (tmpfile, hash, size, name) in backendManager.GetFilesOverlappedAsync(filteredList.Select(x => new RemoteVolumeMapper(x.Value)), allowParityRepair: true, cancellationToken).ConfigureAwait(false))
                {
                    var flentry = filteredListMap[name];
                    using (tmpfile)
                    using (var rd = new FilesetVolumeReader(flentry.CompressionModule, tmpfile, m_options, name))
                    {
                        if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                            return;

                        foreach (var p in from n in rd.Files where Library.Utility.FilterExpression.Matches(filter, n.Path) select n)
                        {
                            if (!res.TryGetValue(p.Path, out var lst))
                            {
                                lst = new List<long>();
                                res[p.Path] = lst;
                                for (var i = 0; i < flindex; i++)
                                    lst.Add(-1);
                            }

                            lst.Add(p.Size);
                        }

                        foreach (var n in from i in res where i.Value.Count < flindex + 1 select i)
                            n.Value.Add(-1);

                        flindex++;
                    }
                }

                SetResult(
                    numberSeq,
                    from n in res
                    orderby n.Key
                    select (Duplicati.Library.Interface.IListResultFile)(new ListResultFile(n.Key, n.Value))
               );
            }
        }

        public static List<KeyValuePair<long, Volumes.IParsedVolume>> ParseAndFilterFilesets(IEnumerable<Duplicati.Library.Interface.IFileEntry> rawlist, Options options)
        {
            var parsedlist = (from n in rawlist
                              let p = Volumes.VolumeBase.ParseFilename(n)
                              where p != null && !p.IsParity && p.FileType == RemoteVolumeType.Files && p.Prefix == options.Prefix
                              orderby p.Time descending
                              select p).ToArray();
            return RestoreHandler.FilterNumberedFilelist(parsedlist, options.Time, options.Version).ToList();
        }

        private class RemoteVolumeMapper(IParsedVolume Volume) : IRemoteVolume
        {
            // Parsed from a listed file, so the file is set
            public string Name => Volume.File!.Name;
            public string? Hash => null;
            // Parsed from a listed file, so the file is set
            public long Size => Volume.File!.Size;
        }

        private static async Task<IEnumerable<IListResultFileset>> CreateResultSequenceAsync(IEnumerable<KeyValuePair<long, IParsedVolume>> filteredList, IBackendManager backendManager, Options options, CancellationToken cancelToken)
        {
            var list = new List<IListResultFileset>();
            // Parsed from a listed file, so the file is set
            var map = filteredList.ToDictionary(x => x.Value.File!.Name, x => x);
            await foreach (var (file, hash, size, name) in backendManager.GetFilesOverlappedAsync(filteredList.Select(x => new RemoteVolumeMapper(x.Value)), allowParityRepair: true, cancelToken).ConfigureAwait(false))
            {
                // We must obtain the partial/full status from the fileset file in the dlist files.
                // Without this, the restore dialog will show all versions as full, or all versions
                // as partial. While the dlist files are already downloaded elsewhere, doing so again
                // here is the most direct way to obtain the partial/full status without a major
                // refactoring. Since restoring directly from the backend files should be a relatively
                // rare event, we can work on improving the performance later.
                using (file)
                {
                    var ent = map[name];
                    var filesetData = VolumeReaderBase.GetFilesetData(ent.Value.CompressionModule, file, options, name);
                    list.Add(new ListResultFileset(ent.Key, filesetData.IsFullBackup ? BackupType.FULL_BACKUP : BackupType.PARTIAL_BACKUP, ent.Value.Time.ToLocalTime(), -1, -1, null, filesetData.SkippedPaths, filesetData.IncompletePaths));
                }
            }

            return list.ToArray();
        }
    }
}
