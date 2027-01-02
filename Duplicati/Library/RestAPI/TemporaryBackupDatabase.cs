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
using Duplicati.Library.Utility;

namespace Duplicati.Server;

/// <summary>
/// The local database of a temporary backup, such as the one a direct restore makes. The database
/// is created when the backup is first used, which is after its path is chosen. A path directly in
/// the temporary folder is open to other users until then: a link put there makes the server create
/// the database, with its own rights, where the link points. The database is therefore given a
/// folder of its own that only the user running the server can access, which also holds the
/// journal and the copies that are made next to the database.
/// </summary>
public static class TemporaryBackupDatabase
{
    /// <summary>
    /// The tag used for logging
    /// </summary>
    private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType(typeof(TemporaryBackupDatabase));

    /// <summary>
    /// The name of the database in its folder
    /// </summary>
    private const string DatabaseName = "temporary-backup.sqlite";

    /// <summary>
    /// Makes a private folder for the database of a temporary backup
    /// </summary>
    /// <returns>The path of the database, which does not exist yet</returns>
    public static string CreatePath()
        => Path.Combine(TempFolder.CreateApplicationFolder(), DatabaseName);

    /// <summary>
    /// Deletes the folder made for the database of a temporary backup, with what is left in it.
    /// A database path that was not made by <see cref="CreatePath"/> is left alone.
    /// </summary>
    /// <param name="databasePath">The database path of the temporary backup</param>
    public static void DeleteFolder(string? databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !string.Equals(Path.GetFileName(databasePath), DatabaseName, StringComparison.Ordinal))
            return;

        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(databasePath));
            if (folder != null)
                TempFolder.DeleteApplicationFolder(folder);
        }
        catch (Exception ex)
        {
            // The folder is removed with the old temporary files later
            Library.Logging.Log.WriteVerboseMessage(LOGTAG, "TemporaryDatabaseFolderNotDeleted", ex, "Failed to delete the folder of the temporary database {0}: {1}", databasePath, ex.Message);
        }
    }
}
