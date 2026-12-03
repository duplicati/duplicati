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
namespace Duplicati.WebserverCore.Dto;

/// <summary>
/// An entry of the combined log of a backup
/// </summary>
/// <param name="Source">Where the entry comes from: <c>Backup</c> for the log of the backup, <c>Server</c> for the server log</param>
/// <param name="Timestamp">When the entry was written, in seconds since the Unix epoch</param>
/// <param name="Type">The type of the entry: the type in the log of the backup, such as <c>Result</c>, or <c>Error</c> for the server log</param>
/// <param name="Message">The message; for a <c>Result</c> entry of the backup, the result as JSON</param>
/// <param name="Exception">The exception, if any</param>
/// <param name="ID">The ID of the entry within its source</param>
/// <param name="OperationID">The operation of the backup the entry belongs to, if it comes from the backup</param>
public sealed record CombinedLogEntryDto(string Source, long Timestamp, string Type, string Message, string? Exception, long ID, long? OperationID);

/// <summary>
/// A page of the combined log of a backup
/// </summary>
/// <param name="Entries">The entries, the newest first</param>
/// <param name="BackupLogAvailable">False if the log of the backup could not be read, so only the server log is listed</param>
/// <param name="BackupLogUnavailableReason"><c>missing</c> if the backup has no database yet, <c>locked</c> if the database is in use, otherwise null</param>
/// <param name="NextOffset">The offset for the next page, or null if there are no older entries</param>
public sealed record CombinedLogOutputDto(CombinedLogEntryDto[] Entries, bool BackupLogAvailable, string? BackupLogUnavailableReason, long? NextOffset);
