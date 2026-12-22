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

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Microsoft.Data.Sqlite;

namespace Duplicati.Library.Main.Database.Local
{
    /// <summary>
    /// Keeps the form of the paths in a local database. Since paths on Linux and macOS are written as in
    /// <see cref="RawFileName"/>, a character in U+EF80 to U+EFFF stands for a byte of a name that is
    /// not valid UTF-8. A path stored by an older version holds such a character only as a real
    /// character of the name. The key <see cref="ConfigurationKey"/> in the <c>Configuration</c> table
    /// says that the stored paths are in the new form, and a dlist file written from the database
    /// says the same in its manifest, so the form follows the data from one system to another.
    /// </summary>
    internal static class RawFileNamesStore
    {
        /// <summary>
        /// The key in the <c>Configuration</c> table that says the paths are in the form of <see cref="RawFileName"/>
        /// </summary>
        public const string ConfigurationKey = "path-encoding";

        /// <summary>
        /// The value of <see cref="ConfigurationKey"/> for that form, the same as the <c>PathEncoding</c> of a manifest
        /// </summary>
        public const string RawValue = "1";

        /// <summary>
        /// The tables and columns that hold paths
        /// </summary>
        private static readonly (string Table, string Column)[] PathColumns =
        {
            ("PathPrefix", "Prefix"),
            ("FileLookup", "Path"),
            ("RestoreTestHistory", "Path")
        };

        /// <summary>
        /// Returns <c>true</c> if the stored paths are in the form of <see cref="RawFileName"/>
        /// </summary>
        /// <param name="connection">The connection</param>
        /// <param name="transaction">The transaction, or <c>null</c></param>
        /// <param name="token">The cancellation token</param>
        /// <returns><c>true</c> if the database says so</returns>
        public static async Task<bool> IsRawAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken token)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"SELECT ""Value"" FROM ""Configuration"" WHERE ""Key"" = @Key";
            cmd.Parameters.AddWithValue("@Key", ConfigurationKey);
            return await cmd.ExecuteScalarAsync(writeLog: false, token).ConfigureAwait(false) is string value && value == RawValue;
        }

        /// <summary>
        /// Says in the database that the stored paths are in the form of <see cref="RawFileName"/>
        /// </summary>
        /// <param name="connection">The connection</param>
        /// <param name="transaction">The transaction, or <c>null</c></param>
        /// <param name="token">The cancellation token</param>
        /// <returns>A task that completes when the key is written</returns>
        public static async Task MarkAsRawAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken token)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"
                DELETE FROM ""Configuration"" WHERE ""Key"" = @Key;
                INSERT INTO ""Configuration"" (""Key"", ""Value"") VALUES (@Key, @Value);";
            cmd.Parameters.AddWithValue("@Key", ConfigurationKey);
            cmd.Parameters.AddWithValue("@Value", RawValue);
            await cmd.ExecuteNonQueryAsync(writeLog: false, token).ConfigureAwait(false);
        }

        /// <summary>
        /// On Linux and macOS, brings the stored paths to the form of <see cref="RawFileName"/> once,
        /// and says so in the database. Elsewhere the paths are left as they are.
        /// </summary>
        /// <param name="connection">The open connection</param>
        /// <param name="token">The cancellation token</param>
        /// <returns>A task that completes when the paths are in the new form</returns>
        public static async Task EnsureRawAsync(SqliteConnection connection, CancellationToken token)
        {
            if (!RawFileName.IsInUse || await IsRawAsync(connection, null, token).ConfigureAwait(false))
                return;

            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(token).ConfigureAwait(false);
            var count = await RewritePathsAsync(connection, transaction, token).ConfigureAwait(false);
            await MarkAsRawAsync(connection, transaction, token).ConfigureAwait(false);
            await transaction.CommitAsync(token).ConfigureAwait(false);

            if (count > 0)
                Logging.Log.WriteInformationMessage(Logging.Log.LogTagFromType(typeof(RawFileNamesStore)), "RewroteRawFileNames", "Rewrote {0} stored paths to the form for names that are not valid UTF-8", count);
        }

        /// <summary>
        /// Rewrites the stored paths that hold a character in U+EF80 to U+EFFF to the form of
        /// <see cref="RawFileName"/>, where such a character keeps its meaning as a real character.
        /// </summary>
        /// <remarks>
        /// The new form writes each such character as three, so a rewritten path is longer than the one
        /// it replaces, and two different paths never get the same new form. A path that is already the
        /// new form of another one is therefore longer than it and holds such characters itself. The
        /// paths are rewritten longest first, so that path has been moved away before the shorter one
        /// takes its value, and a unique index never sees the same value twice, not even between two updates.
        /// </remarks>
        /// <param name="connection">The connection</param>
        /// <param name="transaction">The transaction</param>
        /// <param name="token">The cancellation token</param>
        /// <returns>The number of rewritten paths</returns>
        public static async Task<int> RewritePathsAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken token)
        {
            var count = 0;
            foreach (var (table, column) in PathColumns)
            {
                if (!await TableExistsAsync(connection, transaction, table, token).ConfigureAwait(false))
                    continue;

                var changes = new List<(long ID, int OldLength, string Value)>();
                await using (var cmd = connection.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = $@"SELECT ""ID"", ""{column}"" FROM ""{table}"" WHERE ""{column}"" GLOB @Pattern";
                    cmd.Parameters.AddWithValue("@Pattern", $"*[{RawFileName.FirstEscape}-{RawFileName.LastEscape}]*");
                    await using var reader = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false);
                    while (await reader.ReadAsync(token).ConfigureAwait(false))
                    {
                        var value = reader.GetString(1);
                        if (RawFileName.HasEscapes(value))
                            changes.Add((reader.GetInt64(0), value.Length, RawFileName.FromLegacy(value)));
                    }
                }

                await using (var cmd = connection.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = $@"UPDATE ""{table}"" SET ""{column}"" = @Value WHERE ""ID"" = @ID";
                    var value = cmd.Parameters.Add("@Value", SqliteType.Text);
                    var id = cmd.Parameters.Add("@ID", SqliteType.Integer);
                    foreach (var change in changes.OrderByDescending(x => x.OldLength))
                    {
                        value.Value = change.Value;
                        id.Value = change.ID;
                        await cmd.ExecuteNonQueryAsync(writeLog: false, token).ConfigureAwait(false);
                    }
                }

                count += changes.Count;
            }

            return count;
        }

        /// <summary>
        /// Returns <c>true</c> if the table exists
        /// </summary>
        private static async Task<bool> TableExistsAsync(SqliteConnection connection, SqliteTransaction? transaction, string table, CancellationToken token)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @Name";
            cmd.Parameters.AddWithValue("@Name", table);
            return (long)(await cmd.ExecuteScalarAsync(writeLog: false, token).ConfigureAwait(false) ?? 0L) > 0;
        }
    }
}
