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
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Main.Operation
{
    internal class RestoreControlFilesHandler
    {
        private readonly Options m_options;
        private readonly RestoreControlFilesResults m_result;

        public RestoreControlFilesHandler(Options options, RestoreControlFilesResults result)
        {
            m_options = options;
            m_result = result;
        }

        public async Task RunAsync(IEnumerable<string>? filterstrings, IBackendManager backendManager, Library.Utility.IFilter? compositefilter)
        {
            if (string.IsNullOrEmpty(m_options.Restorepath))
                throw new Exception("Cannot restore control files without --restore-path");
            if (!Directory.Exists(m_options.Restorepath))
                Directory.CreateDirectory(m_options.Restorepath);

            using var tmpdb = new TempFile();
            await using var db = await Database.Local.LocalDatabase.CreateLocalDatabaseAsync(
                File.Exists(m_options.Dbpath) ? m_options.Dbpath : (string)tmpdb, "RestoreControlFiles",
                true,
                null,
                m_result.TaskControl.ProgressToken
            ).ConfigureAwait(false);

            var filter = JoinedFilterExpression.Join(new FilterExpression(filterstrings), compositefilter);

            try
            {
                var filteredList = ListFilesHandler.ParseAndFilterFilesets(await backendManager.ListAsync(null, m_result.TaskControl.ProgressToken).ConfigureAwait(false), m_options);
                if (filteredList.Count == 0)
                    throw new Exception("No filesets found on remote target");

                var lastEx = new Exception("No suitable files found on remote target");

                foreach (var fileversion in filteredList)
                    try
                    {
                        if (!await m_result.TaskControl.ProgressRendevouzAsync().ConfigureAwait(false))
                        {
                            await backendManager.WaitForEmptyAsync(db, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                            return;
                        }

                        // Parsed from a listed file, so the file is set
                        var file = fileversion.Value.File!;
                        var entry = await db
                            .GetRemoteVolumeAsync(file.Name, m_result.TaskControl.ProgressToken)
                            .ConfigureAwait(false);

                        var res = new List<string>();

                        // We do not want to match the manifest settings to the current settings,
                        // as we only want to access the control files
                        var readopts = new Options(m_options.RawOptions);
                        readopts.RawOptions["dont-read-manifests"] = "true";

                        using (var tmpfile = await backendManager.GetAsync(file.Name, entry.Hash, entry.Size < 0 ? file.Size : entry.Size, allowParityRepair: true, m_result.TaskControl.ProgressToken).ConfigureAwait(false))
                        using (var tmp = new Volumes.FilesetVolumeReader(RestoreHandler.GetCompressionModule(file.Name), tmpfile, readopts, file.Name))
                            foreach (var cf in tmp.ControlFiles)
                                if (FilterExpression.Matches(filter, cf.Key))
                                {
                                    // Control files are stored as plain filenames, so reject anything
                                    // that would resolve outside the restore folder (e.g. "../escape.txt")
                                    if (string.IsNullOrEmpty(cf.Key) || cf.Key != Path.GetFileName(cf.Key) || cf.Key == "." || cf.Key == "..")
                                        throw new UserInformationException($"Control file name is not a plain filename: {cf.Key}", "ControlFilePathTraversal");

                                    var targetpath = Path.Combine(m_options.Restorepath, cf.Key);
                                    if (!Util.IsPathInsideTarget(targetpath, m_options.Restorepath))
                                        throw new UserInformationException($"Path traversal detected: {cf.Key} resolves outside {m_options.Restorepath}", "ControlFilePathTraversal");

                                    using (var ts = File.Create(targetpath))
                                        await Library.Utility.Utility.CopyStreamAsync(cf.Value, ts, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
                                    res.Add(targetpath);
                                }

                        m_result.SetResult(res);

                        lastEx = null;
                        break;
                    }
                    catch (Exception ex)
                    {
                        lastEx = ex;
                        if (ex.IsAbortException())
                            throw;
                    }

                if (lastEx != null)
                    throw lastEx;
            }
            finally
            {
                await backendManager.WaitForEmptyAsync(db, m_result.TaskControl.ProgressToken).ConfigureAwait(false);
            }
        }
    }
}
