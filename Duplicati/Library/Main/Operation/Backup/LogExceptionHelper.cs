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
using System.IO;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Main.Operation.Backup;

/// <summary>
/// Helper class to log path exceptions in a common way
/// </summary>
public static class LogExceptionHelper
{
    /// <summary>
    /// Logs a path warning message, using exception detection for the appropriate message
    /// </summary>
    /// <param name="ex">The exception to log</param>
    /// <param name="logtag">The log tag to use for the message</param>
    /// <param name="id">The id to use for the message</param>
    /// <param name="path">The path to use for the message</param>
    /// <param name="message">The message to log</param>
    public static void LogCommonWarning(Exception? ex, string logtag, string id, string path, string message = "Failed to process path: {0}")
        => LogCommonWarning(ex, logtag, id, path, FileAttributes.None, message);

    /// <summary>
    /// Logs a path warning message, using exception detection and the entry attributes for the appropriate message
    /// </summary>
    /// <param name="ex">The exception to log</param>
    /// <param name="logtag">The log tag to use for the message</param>
    /// <param name="id">The id to use for the message</param>
    /// <param name="path">The path to use for the message</param>
    /// <param name="attributes">The attributes of the entry, as read during enumeration</param>
    /// <param name="message">The message to log</param>
    public static void LogCommonWarning(Exception? ex, string logtag, string id, string path, FileAttributes attributes, string message)
    {
        // For known, expected path problems the warning message already describes the cause,
        // so the exception (and its stack trace) is not attached: it would only bloat the logs
        // (issue #6426). The fallback below keeps the exception so genuinely unexpected failures
        // remain fully debuggable.
        // Each warning records the path (see Warn below): a run driven by a change list retries
        // the paths that failed, and the version records them. A skip decided by the provider is
        // final, and a full scan would skip the entry again, so it is not recorded.

        // The provider decided the entry is to be left out, for a reason that is final and
        // expected, so the user is informed and not warned
        if (ex is SourceEntrySkippedException)
            Log.WriteInformationMessage(logtag, "SourceEntrySkipped", "Skipping path {0}: {1}", path, ex.Message);
        else if (ex.IsPathNotFoundException())
            Warn("PathNotFound", null, "Excluding path due to path not found: {0}", path);
        // The provider knows why the service refused the entry, and the reason tells the user
        // what must change for it to be backed up
        else if (ex is SourceEntryAccessDeniedException denied)
            Warn("PermissionDenied", null, "Excluding path due to permission denied: {0} (reason: {1})", path, denied.Reason);
        // A placeholder from a sync tool (OneDrive, Dropbox, Google Drive, ...) or a file moved to
        // tiered storage opens fine, but the read fails with an unhelpful error such as
        // ERROR_INVALID_FUNCTION when the provider cannot fetch the content. The error code alone
        // does not identify the cause, but the attributes read during enumeration do.
        else if ((ex is IOException || ex is UnauthorizedAccessException) && (attributes & ExtendedFileAttributes.NonLocalAttributes) != 0)
            Warn("NonLocalFile", null, "Excluding path because the file is not stored locally and could not be read, use --exclude-non-local-files to skip such files: {0}", path);
        else if (ex.IsPermissionDeniedException())
            Warn("PermissionDenied", null, "Excluding path due to permission denied: {0}", path);
        else if (ex.IsFileLockedException())
            Warn("FileLocked", null, "Excluding path due to file locked: {0}", path);
        else if (ex.IsPathTooLongException())
            Warn("PathTooLong", null, "Excluding path due to path too long: {0}", path);
        else
            Warn(id, ex, message, path);

        // The path is recorded with the id of the warning, which tells why it failed
        void Warn(string warningId, Exception? exception, string format, params object?[] args)
        {
            FailedPathRecorder.Record(path, warningId);
            Log.WriteWarningMessage(logtag, warningId, exception, format, args);
        }
    }
}