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
using System.Threading;
using CoCoL;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Operation.Common;
using Duplicati.Library.Utility;
using System.Threading.Tasks;

namespace Duplicati.Library.Main.Operation.Backup
{
    /// <summary>
    /// This class runs a process which opens a file and outputs data blocks for processing
    /// </summary>
    internal static class FileBlockProcessor
    {
        /// <summary>
        /// The tag to use for log messages
        /// </summary>
        private static readonly string FILELOGTAG = Logging.Log.LogTagFromType(typeof(FileBlockProcessor)) + ".FileEntry";

        /// <summary>
        /// Opens a source file for reading. Opening a file is a synchronous call that does not
        /// look at the cancellation token, and one that is stuck, as on a network share that
        /// stopped answering, would hold up the backup; so the file is opened on its own, and it
        /// is no longer waited for once the operation is aborted. A file that opens after that is
        /// closed again.
        /// </summary>
        /// <param name="entry">The entry to open</param>
        /// <param name="token">The token that aborts the operation</param>
        /// <returns>The opened stream</returns>
        private static Task<Stream> OpenReadAsync(ISourceProviderEntry entry, CancellationToken token)
            => Task.Run(() => entry.OpenRead(token), CancellationToken.None)
                .UntilCancelledAsync(token, static stream => stream.Dispose());

        public static Task RunAsync(Channels channels, Options options, BackupDatabase database, BackupStatsCollector stats, ITaskReader taskreader)
        {
            return AutomationExtensions.RunTask(
            new
            {
                Input = channels.AcceptedChangedFile.AsRead(),
                StreamBlockChannel = channels.StreamBlock.AsWrite(),
            },

            async self =>
            {
                while (true)
                {
                    var e = await self.Input.ReadAsync().ConfigureAwait(false);

                    // We ignore the stop signal, but not the pause and terminate
                    await taskreader.ProgressRendevouzAsync().ConfigureAwait(false);

                    try
                    {
                        var hint = options.GetCompressionHintFromFilename(e.Entry.Path);
                        var oldHash = e.OldId < 0 ? null : await database.GetFileHashAsync(e.OldId, taskreader.ProgressToken).ConfigureAwait(false);

                        StreamProcessResult filestreamdata;

                        // Process metadata and actual data in parallel
                        var metatask =
                            Task.Run(async () =>
                            {
                                // If we have determined that metadata has not changed, just grab the ID
                                if (!e.MetadataChanged)
                                {
                                    var res = await database.GetMetadataIDAsync(e.MetaHashAndSize.FileHash, e.MetaHashAndSize.Blob.Length, taskreader.ProgressToken).ConfigureAwait(false);
                                    if (res.Item1)
                                        return res.Item2;

                                    Logging.Log.WriteWarningMessage(FILELOGTAG, "UnexpectedMetadataLookup", null, "Metadata was reported as not changed, but still requires being added?\nHash: {0}, Length: {1}, ID: {2}, Path: {3}", e.MetaHashAndSize.FileHash, e.MetaHashAndSize.Blob.Length, res.Item2, e.Entry.Path);
                                    e.MetadataChanged = true;
                                }

                                return (await MetadataPreProcess.AddMetadataToOutputAsync(e.Entry.Path, e.MetaHashAndSize, database, self.StreamBlockChannel, taskreader.ProgressToken).ConfigureAwait(false)).Item2;
                            });

                        // The metadata is not waited for if the data fails, as it does when the backup is
                        // aborted, so an error in it is observed here and is not reported as unobserved later
                        _ = metatask.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

                        using (var fs = await OpenReadAsync(e.Entry, taskreader.ProgressToken).ConfigureAwait(false))
                            filestreamdata = await StreamBlock.ProcessStreamAsync(self.StreamBlockChannel, e.Entry.Path, fs, false, hint).ConfigureAwait(false);

                        await stats.AddOpenedFileAsync(filestreamdata.Streamlength).ConfigureAwait(false);

                        // The size of an entry of a sequential source, such as a table in a database dump,
                        // is often not known before it is read, and it then counted as nothing when the
                        // entry was examined. What was read is its size, so the size of the source in the
                        // report is that of the stream and not only of the entries that knew theirs.
                        if (e.Entry is ISequentialSourceProviderEntry && e.Entry.Size < 0)
                            await stats.AddExaminedFilesAsync(0, filestreamdata.Streamlength).ConfigureAwait(false);

                        var metadataid = await metatask.ConfigureAwait(false);

                        // A streamed source that failed part-way must not replace the entry of the previous
                        // backup with a damaged copy. The previous entry is carried forward under its name,
                        // so it stays referenced by the new version, and the data that did arrive is kept
                        // under another name, as it is already on its way to the destination.
                        if (filestreamdata.StreamFailure != null)
                        {
                            var hasPartialData = filestreamdata.Blocksetid >= 0;
                            var hasPrevious = e.OldId >= 0;

                            if (hasPartialData)
                                await database.AddFileAsync(e.PathPrefixID, e.Filename + StreamedSource.PartialEntrySuffix, e.LastWrite, filestreamdata.Blocksetid, metadataid, taskreader.ProgressToken).ConfigureAwait(false);
                            if (hasPrevious)
                                await database.AddUnmodifiedAsync(e.OldId, e.OldModified, taskreader.ProgressToken).ConfigureAwait(false);

                            FailedPathRecorder.Record(e.Entry.Path, "StreamedSourceFailed");
                            Logging.Log.WriteWarningMessage(FILELOGTAG, "StreamedSourceFailed", filestreamdata.StreamFailure,
                                "The source {0} failed after {1} was read: {2}. {3} {4}",
                                e.Entry.Path,
                                Library.Utility.Utility.FormatSizeString(filestreamdata.Streamlength),
                                filestreamdata.StreamFailure.Message,
                                hasPrevious ? "The copy from the previous backup is kept in this version." : "There is no previous copy, so this version does not have it.",
                                hasPartialData ? $"The data that was read is stored as {e.Entry.Path}{StreamedSource.PartialEntrySuffix}." : "No data was read.");
                            continue;
                        }
                        var filekey = filestreamdata.Streamhash;
                        var filesize = filestreamdata.Streamlength;

                        if (oldHash != filekey)
                        {
                            if (oldHash == null)
                                Logging.Log.WriteVerboseMessage(FILELOGTAG, "NewFile", "New file {0}", e.Entry.Path);
                            else
                                Logging.Log.WriteVerboseMessage(FILELOGTAG, "ChangedFile", "File has changed {0}", e.Entry.Path);

                            if (e.OldId < 0)
                            {
                                await stats.AddAddedFileAsync(filesize);

                                if (options.Dryrun)
                                    Logging.Log.WriteVerboseMessage(FILELOGTAG, "WouldAddNewFile", "Would add new file {0}, size {1}", e.Entry.Path, Library.Utility.Utility.FormatSizeString(filesize));
                            }
                            else
                            {
                                await stats.AddModifiedFileAsync(filesize);

                                if (options.Dryrun)
                                    Logging.Log.WriteVerboseMessage(FILELOGTAG, "WouldAddChangedFile", "Would add changed file {0}, size {1}", e.Entry.Path, Library.Utility.Utility.FormatSizeString(filesize));
                            }

                            await database.AddFileAsync(e.PathPrefixID, e.Filename, e.LastWrite, filestreamdata.Blocksetid, metadataid, taskreader.ProgressToken).ConfigureAwait(false);
                        }
                        else if (e.MetadataChanged)
                        {
                            Logging.Log.WriteVerboseMessage(FILELOGTAG, "FileMetadataChanged", "File has only metadata changes {0}", e.Entry.Path);
                            await database.AddFileAsync(e.PathPrefixID, e.Filename, e.LastWrite, filestreamdata.Blocksetid, metadataid, taskreader.ProgressToken).ConfigureAwait(false);
                        }
                        else if (e.TimestampChanged)
                        {
                            await stats.AddTimestampChangedFileAsync();
                            Logging.Log.WriteVerboseMessage(FILELOGTAG, "FileTimestampChanged", "File has only timestamp changes {0}", e.Entry.Path);
                            await database.AddUnmodifiedAsync(e.OldId, e.LastWrite, taskreader.ProgressToken).ConfigureAwait(false);
                        }
                        else /*if (e.OldId >= 0)*/
                        {
                            // When we write the file to output, update the last modified time
                            Logging.Log.WriteVerboseMessage(FILELOGTAG, "NoFileChanges", "File has not changed {0}", e.Entry.Path);

                            try
                            {
                                await database.AddUnmodifiedAsync(e.OldId, e.LastWrite, taskreader.ProgressToken).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                FailedPathRecorder.Record(e.Entry.Path, "FailedToAddFile");
                                Logging.Log.WriteWarningMessage(FILELOGTAG, "FailedToAddFile", ex, "Failed while attempting to add unmodified file to database: {0}", e.Entry.Path);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (ex.IsRetiredException())
                            return;

                        // An abort is not a problem with the file; the rendezvous above ends the process
                        if (ex.IsAbortException() && taskreader.ProgressToken.IsCancellationRequested)
                            continue;

                        LogExceptionHelper.LogCommonWarning(ex, FILELOGTAG, "FileProcessingFailed", e.Entry.Path, e.Entry.Attributes, "Failed to process path: {0}");
                    }
                }
            });
        }
    }
}

