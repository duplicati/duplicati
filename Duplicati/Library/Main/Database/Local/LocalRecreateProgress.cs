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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SQLiteHelper;
using Newtonsoft.Json;

namespace Duplicati.Library.Main.Database.Local
{
    /// <summary>
    /// Keeps track of how far a recreate of the local database has come, so that one that was interrupted can continue.
    /// The database is built in a file next to the local database, and moved into place once it is complete. The remote
    /// files that are done are listed in that file, and are committed together with what was read from them.
    /// </summary>
    internal sealed class LocalRecreateProgress
    {
        /// <summary>
        /// The log tag to use
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<LocalRecreateProgress>();

        /// <summary>
        /// The version of what is stored. Progress stored with another version is not used.
        /// </summary>
        private const string FORMAT_VERSION = "1";

        /// <summary>
        /// The prefix of the names of the tables that only exist while the database is recreated
        /// </summary>
        public const string TABLE_PREFIX = "RecreateProgress-";

        /// <summary>
        /// The table with the remote files, and if they are done
        /// </summary>
        private const string FILE_TABLE = TABLE_PREFIX + "File";

        /// <summary>
        /// The table with the other values that are needed to continue
        /// </summary>
        private const string STATE_TABLE = TABLE_PREFIX + "State";

        /// <summary>
        /// The suffixes of the files SQLite keeps next to a database
        /// </summary>
        private static readonly string[] SQLITE_SUFFIXES = ["-wal", "-shm", "-journal"];

        /// <summary>
        /// The longest time between two commits while the remote files are processed
        /// </summary>
        internal static TimeSpan CommitInterval = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The database that is being recreated
        /// </summary>
        private readonly LocalDatabase m_db;

        /// <summary>
        /// The names of the remote files that are done
        /// </summary>
        private readonly HashSet<string> m_processed;

        /// <summary>
        /// The time of the last commit, as <see cref="Environment.TickCount64"/>
        /// </summary>
        private long m_lastCommit = Environment.TickCount64;

        private LocalRecreateProgress(LocalDatabase db, HashSet<string> processed, bool continues)
        {
            m_db = db;
            m_processed = processed;
            Continues = continues;
        }

        /// <summary>
        /// The version of the program, as stored with the progress. A recreate that was interrupted
        /// with another version starts over, so that a correction to the recreate is not left out.
        /// </summary>
        private static string ProgramVersion => AutoUpdater.UpdaterManager.SelfVersion.Version ?? "";

        /// <summary>
        /// True if this continues with a database that an interrupted recreate has left,
        /// which can hold remote files even if none of them are done
        /// </summary>
        public bool Continues { get; }

        /// <summary>
        /// Gets the file that holds a local database while it is recreated
        /// </summary>
        /// <param name="dbpath">The path to the local database</param>
        /// <returns>The path to the file</returns>
        public static string GetPath(string dbpath) => dbpath + "-recreate";

        /// <summary>
        /// Deletes what an interrupted recreate has left, if anything
        /// </summary>
        /// <param name="dbpath">The path to the local database</param>
        public static void Delete(string dbpath)
        {
            var path = GetPath(dbpath);
            foreach (var file in SQLITE_SUFFIXES.Select(x => path + x).Prepend(path))
                if (File.Exists(file))
                    File.Delete(file);
        }

        /// <summary>
        /// Moves a recreated database into place. It must be closed.
        /// </summary>
        /// <param name="dbpath">The path to the local database</param>
        public static async Task MoveIntoPlaceAsync(string dbpath)
        {
            var path = GetPath(dbpath);

            // Files left from a database that is gone would be taken for a part of this one
            if (!File.Exists(dbpath))
                foreach (var file in SQLITE_SUFFIXES.Select(x => dbpath + x).Where(File.Exists))
                    File.Delete(file);

            // Closing the database empties and removes this file, but the data is lost if one is left behind
            var movedWal = File.Exists(path + "-wal");
            if (movedWal)
                File.Move(path + "-wal", dbpath + "-wal");

            try
            {
                // Another program, such as a virus scanner, can hold on to the file for a moment
                for (var attempt = 1; ; attempt++)
                    try
                    {
                        File.Move(path, dbpath);
                        return;
                    }
                    catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException && !File.Exists(dbpath))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(attempt)).ConfigureAwait(false);
                    }
            }
            catch (Exception) when (movedWal)
            {
                // The two files belong together, so the database is left as it was
                try
                {
                    File.Move(dbpath + "-wal", path + "-wal");
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteWarningMessage(LOGTAG, "RecreateWalNotMovedBack", ex, "Failed to move {0} back to {1}: {2}", dbpath + "-wal", path + "-wal", ex.Message);
                }

                throw;
            }
        }

        /// <summary>
        /// Checks if an interrupted recreate can continue: it must have stored its progress,
        /// and the remote files must be the ones that were there when it started
        /// </summary>
        /// <param name="dbpath">The path to the local database</param>
        /// <param name="remoteFiles">The names and sizes of the remote files</param>
        /// <param name="token">The cancellation token</param>
        /// <returns>True if the recreate can continue</returns>
        public static async Task<bool> CanContinueAsync(string dbpath, IReadOnlyDictionary<string, long> remoteFiles, CancellationToken token)
        {
            var path = GetPath(dbpath);
            if (!File.Exists(path))
                return false;

            try
            {
                await using var connection = await SQLiteLoader.LoadConnectionAsync(path).ConfigureAwait(false);
                await using var cmd = connection.CreateCommand();
                var tables = await cmd
                    .SetCommandAndParameters(@"SELECT COUNT(*) FROM ""sqlite_master"" WHERE ""type"" = 'table' AND ""name"" IN (@File, @State)")
                    .SetParameterValue("@File", FILE_TABLE)
                    .SetParameterValue("@State", STATE_TABLE)
                    .ExecuteScalarInt64Async(false, 0, token)
                    .ConfigureAwait(false);
                if (tables != 2)
                    return false;

                var version = await cmd
                    .SetCommandAndParameters($@"SELECT ""Value"" FROM ""{STATE_TABLE}"" WHERE ""Name"" = 'version'")
                    .ExecuteScalarAsync(false, token)
                    .ConfigureAwait(false);
                if (version as string != FORMAT_VERSION)
                    return false;

                var programVersion = await cmd
                    .SetCommandAndParameters($@"SELECT ""Value"" FROM ""{STATE_TABLE}"" WHERE ""Name"" = 'program-version'")
                    .ExecuteScalarAsync(false, token)
                    .ConfigureAwait(false);
                if (programVersion as string != ProgramVersion)
                {
                    Logging.Log.WriteInformationMessage(LOGTAG, "RecreateStartsOverNewVersion", "The recreate was interrupted with version {0}, and this is version {1}, so it starts over", programVersion, ProgramVersion);
                    return false;
                }

                var known = 0;
                await using var rd = await cmd
                    .SetCommandAndParameters($@"SELECT ""Name"", ""Size"" FROM ""{FILE_TABLE}""")
                    .ExecuteReaderAsync(false, token)
                    .ConfigureAwait(false);
                while (await rd.ReadAsync(token).ConfigureAwait(false))
                {
                    known++;
                    if (!remoteFiles.TryGetValue(rd.GetString(0), out var size) || size != rd.GetInt64(1))
                    {
                        known = -1;
                        break;
                    }
                }

                if (known == remoteFiles.Count)
                    return true;

                Logging.Log.WriteInformationMessage(LOGTAG, "RecreateStartsOver", "The files at the destination have changed since the recreate was interrupted, so it starts over");
                return false;
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "RecreateProgressUnreadable", ex, "The progress of the interrupted recreate in {0} cannot be read, so the recreate starts over: {1}", path, ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Starts to keep track of a recreate, or continues with what an interrupted one has stored
        /// </summary>
        /// <param name="db">The database that is being recreated</param>
        /// <param name="remoteFiles">The names and sizes of the remote files</param>
        /// <param name="continues">True if the database is one that an interrupted recreate has left, as <see cref="CanContinueAsync"/> found</param>
        /// <param name="token">The cancellation token</param>
        /// <returns>The progress</returns>
        public static async Task<LocalRecreateProgress> OpenAsync(LocalDatabase db, IReadOnlyDictionary<string, long> remoteFiles, bool continues, CancellationToken token)
        {
            await using var cmd = db.Connection.CreateCommand(db.Transaction);
            await cmd.ExecuteNonQueryAsync($@"
                CREATE TABLE IF NOT EXISTS ""{STATE_TABLE}"" (
                    ""Name"" TEXT NOT NULL PRIMARY KEY,
                    ""Value"" TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS ""{FILE_TABLE}"" (
                    ""Name"" TEXT NOT NULL PRIMARY KEY,
                    ""Size"" INTEGER NOT NULL,
                    ""Processed"" INTEGER NOT NULL
                );
                INSERT OR IGNORE INTO ""{STATE_TABLE}"" (""Name"", ""Value"") VALUES ('version', '{FORMAT_VERSION}');
            ", token).ConfigureAwait(false);

            await cmd
                .SetCommandAndParameters($@"INSERT OR IGNORE INTO ""{STATE_TABLE}"" (""Name"", ""Value"") VALUES ('program-version', @Value)")
                .SetParameterValue("@Value", ProgramVersion)
                .ExecuteNonQueryAsync(false, token)
                .ConfigureAwait(false);

            await using (var insert = db.Connection.CreateCommand(db.Transaction))
            {
                insert.SetCommandAndParameters($@"INSERT OR IGNORE INTO ""{FILE_TABLE}"" (""Name"", ""Size"", ""Processed"") VALUES (@Name, @Size, 0)");
                foreach (var (name, size) in remoteFiles)
                    await insert
                        .SetParameterValue("@Name", name)
                        .SetParameterValue("@Size", size)
                        .ExecuteNonQueryAsync(false, token)
                        .ConfigureAwait(false);
            }

            // An index file that failed is tried again, and must not link to the same volumes twice
            await cmd.ExecuteNonQueryAsync($@"
                DELETE FROM ""IndexBlockLink""
                WHERE ""IndexVolumeID"" IN (
                    SELECT ""Remotevolume"".""ID""
                    FROM ""Remotevolume""
                    INNER JOIN ""{FILE_TABLE}"" ON ""{FILE_TABLE}"".""Name"" = ""Remotevolume"".""Name""
                    WHERE ""{FILE_TABLE}"".""Processed"" = 0
                )
            ", token).ConfigureAwait(false);

            var processed = new HashSet<string>(StringComparer.Ordinal);
            await using (var rd = await cmd
                .SetCommandAndParameters($@"SELECT ""Name"" FROM ""{FILE_TABLE}"" WHERE ""Processed"" != 0")
                .ExecuteReaderAsync(false, token)
                .ConfigureAwait(false))
                while (await rd.ReadAsync(token).ConfigureAwait(false))
                    processed.Add(rd.GetString(0));

            await db.Transaction.CommitAsync("CommitRecreateProgressStart", token: token).ConfigureAwait(false);
            return new LocalRecreateProgress(db, processed, continues);
        }

        /// <summary>
        /// The number of remote files that are done
        /// </summary>
        public int ProcessedCount => m_processed.Count;

        /// <summary>
        /// Checks if a remote file is done
        /// </summary>
        /// <param name="name">The name of the file</param>
        /// <returns>True if the file is done</returns>
        public bool IsProcessed(string name) => m_processed.Contains(name);

        /// <summary>
        /// Marks a remote file as done. It is stored with the next commit.
        /// </summary>
        /// <param name="name">The name of the file</param>
        /// <param name="token">The cancellation token</param>
        public async Task MarkProcessedAsync(string name, CancellationToken token)
        {
            await using var cmd = m_db.Connection.CreateCommand(m_db.Transaction);
            await cmd
                .SetCommandAndParameters($@"UPDATE ""{FILE_TABLE}"" SET ""Processed"" = 1 WHERE ""Name"" = @Name")
                .SetParameterValue("@Name", name)
                .ExecuteNonQueryAsync(false, token)
                .ConfigureAwait(false);
            m_processed.Add(name);
        }

        /// <summary>
        /// Checks if it is time to commit
        /// </summary>
        public bool IsCommitDue => TimeSpan.FromMilliseconds(Environment.TickCount64 - m_lastCommit) >= CommitInterval;

        /// <summary>
        /// Commits what was read from the files, and that they are done
        /// </summary>
        /// <param name="token">The cancellation token</param>
        public async Task CommitAsync(CancellationToken token)
        {
            await m_db.Transaction.CommitAsync("CommitRecreateProgress", token: token).ConfigureAwait(false);
            m_lastCommit = Environment.TickCount64;
        }

        /// <summary>
        /// Stores the version labels, which are applied as the last step. They are stored with the next commit.
        /// </summary>
        /// <param name="labels">The labels</param>
        /// <param name="token">The cancellation token</param>
        public async Task SetLabelsAsync(IReadOnlyDictionary<DateTime, string> labels, CancellationToken token)
        {
            await using var cmd = m_db.Connection.CreateCommand(m_db.Transaction);
            await cmd
                .SetCommandAndParameters($@"INSERT OR REPLACE INTO ""{STATE_TABLE}"" (""Name"", ""Value"") VALUES ('labels', @Value)")
                .SetParameterValue("@Value", JsonConvert.SerializeObject(labels.Select(x => (x.Key.ToUniversalTime().Ticks, x.Value))))
                .ExecuteNonQueryAsync(false, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the version labels
        /// </summary>
        /// <param name="token">The cancellation token</param>
        /// <returns>The labels, or null if there are none</returns>
        public async Task<IReadOnlyDictionary<DateTime, string>?> GetLabelsAsync(CancellationToken token)
        {
            await using var cmd = m_db.Connection.CreateCommand(m_db.Transaction);
            var value = await cmd
                .SetCommandAndParameters($@"SELECT ""Value"" FROM ""{STATE_TABLE}"" WHERE ""Name"" = 'labels'")
                .ExecuteScalarAsync(false, token)
                .ConfigureAwait(false) as string;

            return value == null
                ? null
                : JsonConvert.DeserializeObject<List<(long Ticks, string Label)>>(value)?
                    .ToDictionary(x => new DateTime(x.Ticks, DateTimeKind.Utc), x => x.Label);
        }

        /// <summary>
        /// Removes the tables that only exist while the database is recreated, once it is complete
        /// </summary>
        /// <param name="token">The cancellation token</param>
        public async Task RemoveAsync(CancellationToken token)
        {
            var tables = new List<string>();
            await using var cmd = m_db.Connection.CreateCommand(m_db.Transaction);
            await using (var rd = await cmd
                .SetCommandAndParameters(@"SELECT ""name"" FROM ""sqlite_master"" WHERE ""type"" = 'table' AND substr(""name"", 1, @Length) = @Prefix")
                .SetParameterValue("@Length", TABLE_PREFIX.Length)
                .SetParameterValue("@Prefix", TABLE_PREFIX)
                .ExecuteReaderAsync(false, token)
                .ConfigureAwait(false))
                while (await rd.ReadAsync(token).ConfigureAwait(false))
                    tables.Add(rd.GetString(0));

            // The copies made when the blockset entries could not be inserted are for a bug report
            foreach (var table in tables.Where(x => !x.EndsWith("-Failure", StringComparison.Ordinal)))
                await cmd.ExecuteNonQueryAsync($@"DROP TABLE ""{table}""", token).ConfigureAwait(false);

            await m_db.Transaction.CommitAsync("CommitRecreateProgressRemoved", token: token).ConfigureAwait(false);
        }
    }
}
