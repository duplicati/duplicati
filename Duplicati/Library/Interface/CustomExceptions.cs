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
using System.Net.Http.Headers;
using Duplicati.Library.Localization.Short;

namespace Duplicati.Library.Interface
{
    /// <summary>
    /// A special exception that gives the user information on how to proceed.
    /// Use this exception if the message is directed at the end user, and supplies
    /// some guidance or explanation for the error. Exceptions of this type will
    /// suppress the stack trace by default, on commandline output
    /// </summary>
    [Serializable]
    public class UserInformationException : Exception
    {
        /// <summary>
        /// The help ID for the exception
        /// </summary>
        public readonly string HelpID;

        public UserInformationException(string message, string helpId)
            : base(message)
        {
            HelpID = helpId;
        }

        public UserInformationException(string message, string helpId, Exception? innerException)
            : base(message, innerException)
        {
            HelpID = helpId;
        }
    }

    /// <summary>
    /// An exception indicating that the requested folder is missing
    /// </summary>
    [Serializable]
    public class FolderMissingException : UserInformationException
    {
        public FolderMissingException()
            : base(Strings.Common.FolderMissingError, "FolderMissing")
        { }

        public FolderMissingException(string message)
            : base(message, "FolderMissing")
        { }

        public FolderMissingException(Exception innerException)
            : base(Strings.Common.FolderMissingError, "FolderMissing", innerException)
        { }

        public FolderMissingException(string message, Exception innerException)
            : base(message, "FolderMissing", innerException)
        { }
    }

    /// <summary>
    /// An exception indicating that the destination refused the access to the requested folder
    /// </summary>
    [Serializable]
    public class FolderAccessDeniedException : UserInformationException
    {
        /// <summary>
        /// Creates a new exception
        /// </summary>
        /// <param name="message">The message to show, with the name of the folder</param>
        /// <param name="innerException">The error of the destination</param>
        public FolderAccessDeniedException(string message, Exception innerException)
            : base(message, "FolderAccessDenied", innerException)
        { }
    }

    /// <summary>
    /// An exception indicating that the requested folder is missing
    /// </summary>
    [Serializable]
    public class FileMissingException : UserInformationException
    {
        public FileMissingException()
            : base(LC.L("The requested file does not exist"), "FileMissing")
        { }

        public FileMissingException(string message)
            : base(message, "FileMissing")
        { }

        public FileMissingException(Exception innerException)
            : base(LC.L("The requested file does not exist"), "FileMissing", innerException)
        { }

        public FileMissingException(string message, Exception innerException)
            : base(message, "FileMissing", innerException)
        { }
    }

    /// <summary>
    /// An exception indicating that the destination cannot apply object locks,
    /// either because the backend has no locking support or because the
    /// feature is not enabled for the bucket, container or account.
    /// This is a permanent condition, so operations failing with this
    /// exception are not retried.
    /// </summary>
    [Serializable]
    public class ObjectLockNotSupportedException : UserInformationException
    {
        /// <summary>
        /// The default help ID used when no backend specific ID is supplied
        /// </summary>
        public const string DEFAULT_HELP_ID = "ObjectLockNotSupported";

        public ObjectLockNotSupportedException()
            : base(Strings.Common.ObjectLockNotSupportedError, DEFAULT_HELP_ID)
        { }

        public ObjectLockNotSupportedException(string message)
            : base(message, DEFAULT_HELP_ID)
        { }

        public ObjectLockNotSupportedException(string message, Exception innerException)
            : base(message, DEFAULT_HELP_ID, innerException)
        { }

        public ObjectLockNotSupportedException(string message, string helpId)
            : base(message, helpId)
        { }

        public ObjectLockNotSupportedException(string message, string helpId, Exception innerException)
            : base(message, helpId, innerException)
        { }
    }

    /// <summary>
    /// An exception indicating that the destination cannot create hard links, because
    /// the filesystem or share it points at has no hard-link support. This is a
    /// permanent condition, so operations failing with this exception are not retried
    /// and callers fall back to storing the content again.
    /// </summary>
    [Serializable]
    public class HardLinkNotSupportedException : UserInformationException
    {
        /// <summary>
        /// The help ID used for this exception
        /// </summary>
        public const string HELP_ID = "HardLinkNotSupported";

        public HardLinkNotSupportedException()
            : base(Strings.Common.HardLinkNotSupportedError, HELP_ID)
        { }

        public HardLinkNotSupportedException(string message)
            : base(message, HELP_ID)
        { }

        public HardLinkNotSupportedException(string message, Exception innerException)
            : base(message, HELP_ID, innerException)
        { }
    }

    /// <summary>
    /// An exception indicating that the requested folder already existed
    /// </summary>
    [Serializable]
    public class FolderAreadyExistedException : UserInformationException
    {
        public FolderAreadyExistedException()
            : base(Strings.Common.FolderAlreadyExistsError, "FolderAlreadyExists")
        { }

        public FolderAreadyExistedException(string message)
            : base(message, "FolderAlreadyExists")
        { }

        public FolderAreadyExistedException(Exception innerException)
            : base(Strings.Common.FolderAlreadyExistsError, "FolderAlreadyExists", innerException)
        { }

        public FolderAreadyExistedException(string message, Exception innerException)
            : base(message, "FolderAlreadyExists", innerException)
        { }
    }

    /// <summary>
    /// An exception indicating that a folder cannot be created because there is a file with its name.
    /// A backend only throws this when it has found the file, as the caller can delete it.
    /// </summary>
    [Serializable]
    public class FolderIsAFileException : UserInformationException
    {
        public FolderIsAFileException()
            : base(Strings.Common.FolderIsAFileError, "FolderIsAFile")
        { }
    }

    /// <summary>
    /// An exception indicating that the user has cancelled the action
    /// </summary>
    [Serializable]
    public class CancelException : UserInformationException
    {
        public CancelException()
            : base(Strings.Common.CancelExceptionError, "Cancelled")
        { }

        public CancelException(string message)
            : base(message, "Cancelled")
        { }

        public CancelException(Exception innerException)
            : base(Strings.Common.CancelExceptionError, "Cancelled", innerException)
        { }

        public CancelException(string message, Exception innerException)
            : base(message, "Cancelled", innerException)
        { }
    }

    /// <summary>
    /// The reason why an operation is aborted
    /// </summary>
    public enum OperationAbortReason
    {
        /// <summary>
        /// The operation is aborted, but this is considered a normal operation
        /// </summary>
        Normal,
        /// <summary>
        /// The operation is aborted and this should give a warning
        /// </summary>
        Warning,
        /// <summary>
        /// The operation is aborted and this is an error
        /// </summary>
        Error
    }

    /// <summary>
    /// A class that signals the operation should be aborted
    /// </summary>
    [Serializable]
    public class OperationAbortException : UserInformationException
    {
        /// <summary>
        /// The reason for the abort operation
        /// </summary>
        public readonly OperationAbortReason AbortReason;

        public OperationAbortException(OperationAbortReason reason, string message)
            : base(message, "OperationAborted")
        {
            AbortReason = reason;
        }

        public OperationAbortException(OperationAbortReason reason, string message, Exception innerException)
            : base(message, "OperationAborted", innerException)
        {
            AbortReason = reason;
        }
    }

    /// <summary>
    /// An exception indicating that verification of uploaded volumes has failed
    /// due to extra, missing, or duplicate files.
    /// </summary>
    [Serializable]
    public class RemoteListVerificationException : UserInformationException
    {
        public RemoteListVerificationException(string message, string helpId)
            : base(message, helpId)
        { }

        public RemoteListVerificationException(string message, string helpId, Exception innerException)
            : base(message, helpId, innerException)
        { }
    }

    /// <summary>
    /// An exception indicating that the current encryption key does not match the key
    /// used to encrypt the settings.
    /// </summary>
    [Serializable]
    public class SettingsEncryptionKeyMismatchException : UserInformationException
    {
        public SettingsEncryptionKeyMismatchException()
            : base(Strings.Common.SettingsKeyMismatchExceptionError, "SettingsKeyMismatch")
        { }
    }

    /// <summary>
    /// An exception indicating that the current encryption key does not match the key
    /// used to encrypt the settings.
    /// </summary>
    [Serializable]
    public class SettingsEncryptionKeyMissingException : UserInformationException
    {
        public SettingsEncryptionKeyMissingException()
            : base(Strings.Common.SettingsKeyMissingExceptionError, "SettingsKeyMissing")
        { }
    }

    /// <summary>
    /// An exception for carrying the Retry-After header value on 429 Exceptions
    /// </summary>
    [Serializable]
    public class TooManyRequestException(RetryConditionHeaderValue? retryAfter) : Exception
    {
        public readonly RetryConditionHeaderValue? RetryAfter = retryAfter;
    }

    /// <summary>
    /// An exception indicating that the database state is inconsistent
    /// </summary>
    [Serializable]
    public class DatabaseInconsistencyException : UserInformationException
    {
        public DatabaseInconsistencyException(string message)
            : base(message, "DatabaseInconsistency")
        { }

        public DatabaseInconsistencyException(string message, string helpId)
            : base(message, helpId)
        { }

        public DatabaseInconsistencyException(string message, Exception innerException)
            : base(message, "DatabaseInconsistency", innerException)
        { }

        public DatabaseInconsistencyException(string message, string helpId, Exception innerException)
            : base(message, helpId, innerException)
        { }
    }

    /// <summary>
    /// Exception indicating that the test failed after the connection was established and authenticated
    /// </summary>
    [Serializable]
    public class TestAfterConnectException : UserInformationException
    {
        public TestAfterConnectException(string message, string helpId)
            : base(message, helpId)
        { }

        public TestAfterConnectException(string message, string helpId, Exception innerException)
            : base(message, helpId, innerException)
        { }
    }

    /// <summary>
    /// Exception indicating that the backup database is currently locked by another running operation
    /// and cannot be accessed concurrently.
    /// </summary>
    [Serializable]
    public class DatabaseLockedException : UserInformationException
    {
        /// <summary>
        /// The path to the database file that is locked.
        /// </summary>
        public readonly string DatabasePath;

        public DatabaseLockedException(string databasePath)
            : base(LC.L("The backup database is currently in use by another operation and cannot be accessed concurrently. Please wait for the running operation to finish and try again."), "DatabaseLocked")
        {
            DatabasePath = databasePath;
        }

        public DatabaseLockedException(string databasePath, Exception innerException)
            : base(LC.L("The backup database is currently in use by another operation and cannot be accessed concurrently. Please wait for the running operation to finish and try again."), "DatabaseLocked", innerException)
        {
            DatabasePath = databasePath;
        }

        public DatabaseLockedException(string message, string helpId, Exception innerException)
            : base(message, helpId, innerException)
        {
            DatabasePath = string.Empty;
        }
    }

    /// <summary>
    /// Thrown by a source provider when an entry it listed turns out, on reading, to be one
    /// the backup should leave out: the reason is final and expected, such as content the
    /// account used for the backup is not allowed, so the backup records it as information
    /// rather than a warning, and change tracking does not hold the entry back for another
    /// attempt. The message says what was skipped and why.
    /// </summary>
    [Serializable]
    public class SourceEntrySkippedException : Exception
    {
        public SourceEntrySkippedException(string message, Exception innerException)
            : base(message, innerException)
        {
        }
    }

    /// <summary>
    /// Thrown by a source provider when the remote service refuses an entry to the account
    /// used for the backup and says why. The backup reports it as permission denied, with
    /// the reason, so the warning tells what must change for the entry to be backed up.
    /// </summary>
    [Serializable]
    public class SourceEntryAccessDeniedException : UnauthorizedAccessException
    {
        /// <summary>
        /// The reason the service gave, in words fit for the warning; it never holds a path
        /// </summary>
        public string Reason { get; }

        public SourceEntryAccessDeniedException(string message, string reason, Exception innerException)
            : base(message, innerException)
        {
            Reason = reason;
        }
    }
}
