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
using System.Data;
using Duplicati.Library.Common.IO;
using Duplicati.Library.SQLiteHelper.DBUpdates;

namespace Duplicati.Library.SQLiteHelper.DBSchemaUpgrades
{
    /// <summary>
    /// Version 24 of the local database. Since then a backup on Linux and macOS writes each byte of a name
    /// that is not valid UTF-8 as a character in U+EF80 to U+EFFF (see <see cref="RawFileName"/>).
    /// A path stored before that holds such a character only as a real character of the name, so
    /// it is rewritten to the new form, which keeps that meaning. Other systems do not use the new
    /// form, and their paths are left as they are.
    /// </summary>
    public class RawFileNamesUpgrade : IDbSchemaUpgrade
    {
        /// <summary>
        /// The tables and columns that hold paths
        /// </summary>
        private static readonly (string Table, string Column)[] PathColumns =
        {
            ("PathPrefix", "Prefix"),
            ("FileLookup", "Path")
        };

        /// <inheritdoc/>
        public void BeforeSql(IDbConnection connection, IDbTransaction? transaction)
        {
        }

        /// <inheritdoc/>
        public void AfterSql(IDbConnection connection, IDbTransaction? transaction)
        {
            if (RawFileName.IsInUse)
                RewritePaths(connection, transaction);
        }

        /// <summary>
        /// Rewrites the stored paths that hold a character in U+EF80 to U+EFFF to the new form
        /// </summary>
        /// <param name="connection">The connection</param>
        /// <param name="transaction">The transaction, or <c>null</c></param>
        /// <returns>The number of rewritten paths</returns>
        public static int RewritePaths(IDbConnection connection, IDbTransaction? transaction)
        {
            var count = 0;
            foreach (var (table, column) in PathColumns)
            {
                if (!TableExists(connection, transaction, table))
                    continue;

                var changes = new List<(long ID, string Value)>();
                using (var cmd = connection.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = $@"SELECT ""ID"", ""{column}"" FROM ""{table}"" WHERE ""{column}"" GLOB @Pattern";
                    AddParameter(cmd, "@Pattern", $"*[{RawFileName.FirstEscape}-{RawFileName.LastEscape}]*");
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var value = reader.GetString(1);
                        if (RawFileName.HasEscapes(value))
                            changes.Add((reader.GetInt64(0), RawFileName.FromLegacy(value)));
                    }
                }

                using (var cmd = connection.CreateCommand())
                {
                    cmd.Transaction = transaction;
                    cmd.CommandText = $@"UPDATE ""{table}"" SET ""{column}"" = @Value WHERE ""ID"" = @ID";
                    var value = AddParameter(cmd, "@Value", "");
                    var id = AddParameter(cmd, "@ID", 0L);
                    foreach (var change in changes)
                    {
                        value.Value = change.Value;
                        id.Value = change.ID;
                        cmd.ExecuteNonQuery();
                    }
                }

                count += changes.Count;
            }

            return count;
        }

        /// <summary>
        /// Returns <c>true</c> if the table exists
        /// </summary>
        private static bool TableExists(IDbConnection connection, IDbTransaction? transaction, string table)
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = @"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @Name";
            AddParameter(cmd, "@Name", table);
            return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
        }

        /// <summary>
        /// Adds a parameter to a command
        /// </summary>
        private static IDbDataParameter AddParameter(IDbCommand cmd, string name, object value)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value;
            cmd.Parameters.Add(p);
            return p;
        }
    }
}
