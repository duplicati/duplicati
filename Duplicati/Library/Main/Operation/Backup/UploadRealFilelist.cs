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
using System.Threading.Tasks;
using Duplicati.Library.Main.Volumes;

namespace Duplicati.Library.Main.Operation.Backup;

internal static class UploadRealFilelist
{
    /// <summary>
    /// The tag used for log messages
    /// </summary>
    private static readonly string LOGTAG = Logging.Log.LogTagFromType(typeof(UploadRealFilelist));

    public static async Task<bool> RunAsync(BackupResults result, BackupDatabase db, IBackendManager backendManager, Options options, FilesetVolumeWriter filesetvolume, long filesetid, Common.ITaskReader taskreader, bool lastWasPartial, bool stoppedBeforeProcessing)
    {
        // We ignore the stop signal, but not the pause and terminate
        await taskreader.ProgressRendevouzAsync().ConfigureAwait(false);

        // A backup stopped before it processed any files has an empty fileset, which would
        // count every file of the previous version as deleted and become a version of its own
        if (stoppedBeforeProcessing)
        {
            Logging.Log.WriteInformationMessage(LOGTAG, "StoppedBeforeProcessing", "The backup was stopped before any files were processed, so no new version is created");
        }
        else
        {
            // Update the reported source and backend changes
            using (new Logging.Timer(LOGTAG, "UpdateChangeStatistics", "UpdateChangeStatistics"))
                await db.UpdateChangeStatisticsAsync(result, taskreader.ProgressToken).ConfigureAwait(false);
        }

        var changeCount =
            result.AddedFiles + result.ModifiedFiles + result.DeletedFiles +
            result.AddedFolders + result.ModifiedFolders + result.DeletedFolders +
            result.AddedSymlinks + result.ModifiedSymlinks + result.DeletedSymlinks;

        var doUpload = !stoppedBeforeProcessing && (options.UploadUnchangedBackups || changeCount > 0 || lastWasPartial);

        //Changes in the filelist triggers a filelist upload
        if (doUpload)
        {
            using (new Logging.Timer(LOGTAG, "UploadNewFileset", "Uploading a new fileset"))
            {
                if (!string.IsNullOrEmpty(options.ControlFiles))
                    foreach (var p in options.ControlFiles.Split(new char[] { System.IO.Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries))
                        filesetvolume.AddControlFile(p, options.GetCompressionHintFromFilename(p));

                // We ignore the stop signal, but not the pause and terminate
                await taskreader.ProgressRendevouzAsync().ConfigureAwait(false);

                await db.WriteFilesetAsync(filesetvolume, filesetid, taskreader.ProgressToken).ConfigureAwait(false);

                // Best effort: store the current set of labels with the backup,
                // so they can be recovered if the local database is recreated
                var labels = await db.GetFilesetLabelsAsync(taskreader.ProgressToken).ConfigureAwait(false);
                if (labels.Length > 0)
                    filesetvolume.AddLabelsFile(labels);

                filesetvolume.Close();

                // We ignore the stop signal, but not the pause and terminate
                await taskreader.ProgressRendevouzAsync().ConfigureAwait(false);

                await db.UpdateRemoteVolumeAsync(filesetvolume.RemoteFilename, RemoteVolumeState.Uploading, -1, null, false, default, null, taskreader.ProgressToken).ConfigureAwait(false);

                if (options.Dryrun)
                {
                    Logging.Log.WriteDryrunMessage(LOGTAG, "WouldUploadFile", "Would upload file: {0}", filesetvolume.RemoteFilename);
                }
                else
                {
                    await db.CommitTransactionAsync("CommitUpdateRemoteVolume", true, taskreader.ProgressToken).ConfigureAwait(false);
                    await backendManager.PutAsync(filesetvolume, null, null, false, () => db.FlushBackendMessagesAndCommitAsync(backendManager, taskreader.ProgressToken), taskreader.ProgressToken).ConfigureAwait(false);
                }
            }
        }
        else
        {
            if (result.TimestampChangedFiles != 0)
            {
                Logging.Log.WriteInformationMessage(LOGTAG, "DetectedTimestampChanges", "Detected timestamp changes, but no data needs to be uploaded, pushing timestamp changes to the latest fileset");
                await db.PushTimestampChangesToPreviousVersionAsync(filesetid, taskreader.ProgressToken).ConfigureAwait(false);
            }

            // The dropped fileset has the same content as the one before it, so the change
            // tracking state the enumeration ended with describes that fileset too
            await db.MoveSourceProviderStateToPreviousFilesetAsync(filesetid, taskreader.ProgressToken).ConfigureAwait(false);
            await db.MoveChangeJournalDataToPreviousFilesetAsync(filesetid, taskreader.ProgressToken).ConfigureAwait(false);

            // The same goes for the version name, but only if the backup compared every file: a stopped
            // backup carries what it did not reach over from the previous fileset, so it finds no
            // changes without knowing that there are none
            if (!string.IsNullOrWhiteSpace(options.VersionName))
            {
                // A dry run makes the change as well, to find out if the name would be used; it is not committed
                var comparedAllFiles = !stoppedBeforeProcessing && !result.PartialBackup;
                if (!comparedAllFiles || !await db.SetPreviousFilesetLabelAsync(filesetid, options.VersionName, taskreader.ProgressToken).ConfigureAwait(false))
                    Logging.Log.WriteInformationMessage(LOGTAG, "VersionNameNotUsed", "No new version is created, so the version name \"{0}\" is not used", options.VersionName);
                else if (options.Dryrun)
                    Logging.Log.WriteDryrunMessage(LOGTAG, "WouldSetVersionNameOnLatestVersion", "Nothing has changed, so no new version would be created and the latest version would be named \"{0}\"", options.VersionName);
                else
                    Logging.Log.WriteInformationMessage(LOGTAG, "VersionNameSetOnLatestVersion", "Nothing has changed, so no new version is created and the latest version is named \"{0}\"", options.VersionName);
            }

            Logging.Log.WriteVerboseMessage(LOGTAG, "RemovingLeftoverTempFile", "removing temp files, as no data needs to be uploaded");
            await db.RemoveRemoteVolumeAsync(filesetvolume.RemoteFilename, taskreader.ProgressToken).ConfigureAwait(false);
        }

        // The changes are counted and the filelist is written, so a dry run has no more use for what it
        // recorded; the steps that follow report what they would do with the backup as it is stored
        if (options.Dryrun)
            await db.RollbackTransactionAsync(taskreader.ProgressToken).ConfigureAwait(false);
        else
            await db.CommitTransactionAsync("CommitUpdateRemoteVolume", true, taskreader.ProgressToken).ConfigureAwait(false);

        return doUpload;
    }
}


