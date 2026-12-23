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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SQLiteHelper;
using Microsoft.Data.Sqlite;

namespace Duplicati.Library.Main.Database.Local
{
    /// <summary>
    /// Keeps the job log of a local database (the operations, their log and the remote log) when the
    /// database is recreated, as it is often what is needed to find out why it had to be recreated
    /// </summary>
    public static class LocalJobLog
    {
        /// <summary>
        /// The log tag to use
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType(typeof(LocalJobLog));

        /// <summary>
        /// Gets the file next to a local database that keeps its job log while the database is deleted
        /// </summary>
        /// <param name="dbpath">The path to the local database</param>
        /// <returns>The path to the file</returns>
        public static string GetSetAsidePath(string dbpath) => dbpath + "-joblog";

        /// <summary>
        /// Deletes a local database, and keeps its job log next to it, so that a recreate of the database
        /// gets it back. The database is deleted even if the log cannot be read from it.
        /// </summary>
        /// <param name="dbpath">The path to the local database</param>
        /// <param name="token">The cancellation token</param>
        public static async Task DeleteDatabaseKeepingLogAsync(string dbpath, CancellationToken token)
        {
            if (File.Exists(dbpath))
            {
                try
                {
                    await SetAsideAsync(dbpath, token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteWarningMessage(LOGTAG, "JobLogNotKept", ex, "Failed to keep the job log of the database {0}: {1}", dbpath, ex.Message);
                }
            }

            File.Delete(dbpath);

            // A database that is deleted is wanted gone, so the next recreate starts from the beginning
            LocalRecreateProgress.Delete(dbpath);
        }

        /// <summary>
        /// Deletes what is kept next to a local database when the backup it belongs to is deleted:
        /// the job log, and the progress of an interrupted recreate
        /// </summary>
        /// <param name="dbpath">The path to the local database</param>
        public static void DeleteAllSetAside(string dbpath)
        {
            DeleteSetAside(dbpath);
            LocalRecreateProgress.Delete(dbpath);
        }

        /// <summary>
        /// Deletes the job log kept next to a local database, if any
        /// </summary>
        /// <param name="dbpath">The path to the local database</param>
        public static void DeleteSetAside(string dbpath)
        {
            var path = GetSetAsidePath(dbpath);
            if (File.Exists(path))
                File.Delete(path);
        }

        /// <summary>
        /// Adds the job log of a local database to the file next to it
        /// </summary>
        /// <param name="dbpath">The path to the local database</param>
        /// <param name="token">The cancellation token</param>
        private static async Task SetAsideAsync(string dbpath, CancellationToken token)
        {
            await using var source = await SQLiteLoader.LoadConnectionAsync(dbpath).ConfigureAwait(false);
            if (!await HasJobLogAsync(source, token).ConfigureAwait(false))
                return;

            await using var target = await SQLiteLoader.LoadConnectionAsync(GetSetAsidePath(dbpath)).ConfigureAwait(false);
            await using var transaction = (SqliteTransaction)await target.BeginTransactionAsync(token).ConfigureAwait(false);
            await using (var cmd = target.CreateCommand(transaction))
            {
                cmd.SetCommandAndParameters(@"
                    CREATE TABLE IF NOT EXISTS ""Operation"" (
                        ""ID"" INTEGER PRIMARY KEY,
                        ""Description"" TEXT NOT NULL,
                        ""Timestamp"" INTEGER NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS ""RemoteOperation"" (
                        ""ID"" INTEGER PRIMARY KEY,
                        ""OperationID"" INTEGER NOT NULL,
                        ""Timestamp"" INTEGER NOT NULL,
                        ""Operation"" TEXT NOT NULL,
                        ""Path"" TEXT NOT NULL,
                        ""Data"" BLOB NULL
                    );
                    CREATE TABLE IF NOT EXISTS ""LogData"" (
                        ""ID"" INTEGER PRIMARY KEY,
                        ""OperationID"" INTEGER NOT NULL,
                        ""Timestamp"" INTEGER NOT NULL,
                        ""Type"" TEXT NOT NULL,
                        ""Message"" TEXT NOT NULL,
                        ""Exception"" TEXT NULL
                    );
                ");
                await cmd.ExecuteNonQueryAsync(false, token).ConfigureAwait(false);
            }

            await CopyAsync(source, target, transaction, token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);
        }

        /// <summary>
        /// Checks if a database has a job log that can be copied
        /// </summary>
        /// <param name="connection">The connection to the database</param>
        /// <param name="token">The cancellation token</param>
        /// <returns>True if the database has the tables of a job log</returns>
        private static async Task<bool> HasJobLogAsync(SqliteConnection connection, CancellationToken token)
        {
            await using var cmd = connection.CreateCommand();
            // The log of a sync job has no operations
            return await cmd.SetCommandAndParameters(@"
                SELECT
                    (SELECT COUNT(*) FROM ""sqlite_master"" WHERE ""type"" = 'table' AND ""name"" IN ('Operation', 'LogData', 'RemoteOperation'))
                    + (SELECT COUNT(*) FROM pragma_table_info('LogData') WHERE ""name"" = 'OperationID')
            ")
                .ExecuteScalarInt64Async(false, 0, token)
                .ConfigureAwait(false) == 4;
        }

        /// <summary>
        /// Copies the job log of a database that is not in use into another database. The operations
        /// get new IDs in the target, and the entries keep their order.
        /// </summary>
        /// <param name="sourcePath">The path to the database to copy from</param>
        /// <param name="target">The connection to copy to</param>
        /// <param name="transaction">The transaction on the target</param>
        /// <param name="token">The cancellation token</param>
        /// <returns>True if there was a job log to copy</returns>
        internal static async Task<bool> CopyFromAsync(string sourcePath, SqliteConnection target, SqliteTransaction transaction, CancellationToken token)
        {
            await using var source = await SQLiteLoader.LoadConnectionAsync(sourcePath).ConfigureAwait(false);
            if (!await HasJobLogAsync(source, token).ConfigureAwait(false))
                return false;

            await CopyAsync(source, target, transaction, token).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Copies the job log from one database to another
        /// </summary>
        /// <param name="source">The connection to copy from</param>
        /// <param name="target">The connection to copy to</param>
        /// <param name="transaction">The transaction on the target</param>
        /// <param name="token">The cancellation token</param>
        private static async Task CopyAsync(SqliteConnection source, SqliteConnection target, SqliteTransaction transaction, CancellationToken token)
        {
            var operationIds = new Dictionary<long, long>();
            await using var read = source.CreateCommand();

            await using (var insert = target.CreateCommand(transaction))
            {
                insert.SetCommandAndParameters(@"
                    INSERT INTO ""Operation"" (""Description"", ""Timestamp"")
                    VALUES (@Description, @Timestamp);
                    SELECT last_insert_rowid();
                ");
                await using var rd = await read.SetCommandAndParameters(@"SELECT ""ID"", ""Description"", ""Timestamp"" FROM ""Operation"" ORDER BY ""ID""")
                    .ExecuteReaderAsync(false, token).ConfigureAwait(false);
                while (await rd.ReadAsync(token).ConfigureAwait(false))
                    operationIds[rd.GetInt64(0)] = await insert
                        .SetParameterValue("@Description", rd.GetString(1))
                        .SetParameterValue("@Timestamp", rd.GetInt64(2))
                        .ExecuteScalarInt64Async(false, -1, token)
                        .ConfigureAwait(false);
            }

            await CopyEntriesAsync(read, target, transaction, operationIds, "LogData", ["Timestamp", "Type", "Message", "Exception"], token).ConfigureAwait(false);
            await CopyEntriesAsync(read, target, transaction, operationIds, "RemoteOperation", ["Timestamp", "Operation", "Path", "Data"], token).ConfigureAwait(false);
        }

        /// <summary>
        /// Copies the entries of a table that belong to an operation, in their order
        /// </summary>
        /// <param name="read">A command on the source database</param>
        /// <param name="target">The connection to copy to</param>
        /// <param name="transaction">The transaction on the target</param>
        /// <param name="operationIds">The new ID of each operation that was copied</param>
        /// <param name="table">The table to copy</param>
        /// <param name="columns">The columns to copy, besides the operation ID</param>
        /// <param name="token">The cancellation token</param>
        private static async Task CopyEntriesAsync(SqliteCommand read, SqliteConnection target, SqliteTransaction transaction, IReadOnlyDictionary<long, long> operationIds, string table, string[] columns, CancellationToken token)
        {
            await using var insert = target.CreateCommand(transaction);
            insert.SetCommandAndParameters($@"
                INSERT INTO ""{table}"" (""OperationID"", {string.Join(", ", Array.ConvertAll(columns, x => $@"""{x}"""))})
                VALUES (@OperationID, {string.Join(", ", Array.ConvertAll(columns, x => "@" + x))})
            ");

            await using var rd = await read.SetCommandAndParameters($@"SELECT ""OperationID"", {string.Join(", ", Array.ConvertAll(columns, x => $@"""{x}"""))} FROM ""{table}"" ORDER BY ""ID""")
                .ExecuteReaderAsync(false, token).ConfigureAwait(false);
            while (await rd.ReadAsync(token).ConfigureAwait(false))
            {
                // An entry of an operation that is gone cannot be shown with it
                if (!operationIds.TryGetValue(rd.GetInt64(0), out var operationId))
                    continue;

                insert.SetParameterValue("@OperationID", operationId);
                for (var i = 0; i < columns.Length; i++)
                    insert.Parameters["@" + columns[i]].Value = rd.IsDBNull(i + 1) ? DBNull.Value : rd.GetValue(i + 1);
                await insert.ExecuteNonQueryAsync(false, token).ConfigureAwait(false);
            }
        }
    }
}
