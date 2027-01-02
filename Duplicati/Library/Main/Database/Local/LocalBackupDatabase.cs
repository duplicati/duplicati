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
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Utility;
using Microsoft.Data.Sqlite;

namespace Duplicati.Library.Main.Database.Local
{

    /// <summary>
    /// A local backup database that stores blocks, files, and metadata for backup operations.
    /// This database is used to track the state of backups and to allow for efficient retrieval of blocks and files.
    /// It supports operations such as finding blocks by hash and size, inserting new blocks, files, and blocksets,
    /// and managing metadata datasets.
    /// </summary>
    internal class LocalBackupDatabase : LocalDatabase
    {
        /// <summary>
        /// The tag used for logging.
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<LocalBackupDatabase>();

        /// <summary>
        /// The command used to find a block by its hash and size.
        /// </summary>
        private SqliteCommand m_findblockCommand = null!;
        /// <summary>
        /// The command used to find a blockset by its full hash and length.
        /// </summary>
        private SqliteCommand m_findblocksetCommand = null!;
        /// <summary>
        /// The command used to find a metadataset by its block hash and size.
        /// </summary>
        private SqliteCommand m_findfilesetCommand = null!;
        /// <summary>
        /// The command used to find a metadataset by its block hash and size.
        /// </summary>
        private SqliteCommand m_findmetadatasetCommand = null!;

        /// <summary>
        /// The command used to insert a block into the database.
        /// </summary>
        private SqliteCommand m_insertblockCommand = null!;

        /// <summary>
        /// The command used to insert a file into the database.
        /// </summary>
        private SqliteCommand m_insertfileCommand = null!;

        /// <summary>
        /// The command used to insert a blockset into the database.
        /// </summary>
        private SqliteCommand m_insertblocksetCommand = null!;
        /// <summary>
        /// The command used to insert a blockset entry into the database.
        /// </summary>
        private SqliteCommand m_insertblocksetentryCommand = null!;
        /// <summary>
        /// The command used to insert a blocklist hash into the database.
        /// </summary>
        private SqliteCommand m_insertblocklistHashesCommand = null!;

        /// <summary>
        /// The command used to insert a metadataset into the database.
        /// </summary>
        private SqliteCommand m_insertmetadatasetCommand = null!;

        /// <summary>
        /// The command used to find a file in the database.
        /// </summary>
        private SqliteCommand m_findfileCommand = null!;
        /// <summary>
        /// The command that finds all files of a fileset in one folder, or <c>null</c> if
        /// the query for a single file is replaced with a test query that this one does not match.
        /// </summary>
        private SqliteCommand? m_findfilesInPrefixCommand;
        /// <summary>
        /// The commands that add a number of known files to the fileset in one statement, by that number.
        /// </summary>
        private readonly Dictionary<int, SqliteCommand> m_insertKnownFilesCommands = new();
        /// <summary>
        /// The command used to select the last modified time of a file.
        /// </summary>
        private SqliteCommand m_selectfilelastmodifiedCommand = null!;
        /// <summary>
        /// The command used to select the last modified time and size of a file.
        /// </summary>
        private SqliteCommand m_selectfilelastmodifiedWithSizeCommand = null!;
        /// <summary>
        /// The command used to select the hash and size of a file's metadata.
        /// </summary>
        private SqliteCommand m_selectfileHashCommand = null!;

        /// <summary>
        /// The command used to insert a file operation into the database.
        /// </summary>
        private SqliteCommand m_insertfileOperationCommand = null!;
        /// <summary>
        /// The command used to select the metadata hash and size of a file.
        /// </summary>
        private SqliteCommand m_selectfilemetadatahashandsizeCommand = null!;
        /// <summary>
        /// The command used to find the first fileset with a block in a blockset.
        /// </summary>
        private SqliteCommand m_getfirstfilesetwithblockinblockset = null!;

        /// <summary>
        /// HashSet of blocklist hashes to track whether a blocklist hash has been seen before.
        /// </summary>
        private HashSet<string> m_blocklistHashes = [];

        /// <summary>
        /// The temporary table with deleted blocks that can be re-used; null if not table is used
        /// </summary>
        private string? m_tempDeletedBlockTable;
        /// <summary>
        /// The in-mmeory lookup for deleted blocks; null if in-memory lookup is not used
        /// </summary>
        private Dictionary<string, Dictionary<long, long>>? m_deletedBlockLookup;
        /// <summary>
        /// The command used to move deleted blocks to the main block table; null if not used
        /// </summary>
        private SqliteCommand? m_moveblockfromdeletedCommand;
        /// <summary>
        /// The command used to find blocks in the deleted blocks table; null if not used
        /// </summary>
        private SqliteCommand? m_findindeletedCommand;

        /// <summary>
        /// The ID of the fileset currently being processed.
        /// </summary>
        private long m_filesetId;

        /// <summary>
        /// Indicates whether the database should log queries for profiling purposes.
        /// </summary>
        private bool m_logQueries;

        /// <summary>
        /// Indicates whether the metadata content should be stored in the database.
        /// </summary>
        private bool m_storeMetadataContent;

        /// <summary>
        /// Initializes a new instance of the <see cref="LocalBackupDatabase"/> class.
        /// This constructor is private to enforce the use of the static and asynchronous CreateAsync methods for instantiation.
        /// </summary>
        /// <param name="path">The path to the database file.</param>
        /// <param name="options">The Duplicati options used by the current operation.</param>
        /// <param name="dbnew">An optional existing instance of <see cref="LocalBackupDatabase"/> to reuse. Used when derived classes need to call the base constructor.</param>
        /// <param name="token">The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that when awaited contains a new instance of <see cref="LocalBackupDatabase"/>.</returns>
        public static async Task<LocalBackupDatabase> CreateAsync(string path, Options options, CancellationToken token, LocalBackupDatabase? dbnew = null)
        {
            dbnew ??= new LocalBackupDatabase();

            dbnew = (LocalBackupDatabase)
                await CreateLocalDatabaseAsync(path, "Backup", false, dbnew, token)
                .ConfigureAwait(false);
            try
            {
                // Post-backup verification shares this connection. Changing temp_store drops
                // existing temporary tables, so set it before the backup creates any.
                if (options.BackupTempTablesOnDisk)
                {
                    await using var cmd = dbnew.Connection.CreateCommand(dbnew.m_rtr);
                    await cmd.ExecuteNonQueryAsync("PRAGMA temp_store = FILE", token).ConfigureAwait(false);
                    Logging.Log.WriteVerboseMessage(LOGTAG, "BackupTempTablesOnDisk", null, "Keeping the temporary tables of the backup in a file");
                }

                dbnew = await CreateAsync(dbnew, options, null, token).ConfigureAwait(false);
            }
            catch
            {
                // The connection is open, but the caller never gets the database that would close
                // it, for instance when an abort cancels the setup
                await ReleaseAfterFailedSetupAsync(dbnew, dbnew.Connection).ConfigureAwait(false);
                throw;
            }
            dbnew.ShouldCloseConnection = true;

            return dbnew;
        }

        /// <summary>
        /// Creates a new instance of <see cref="LocalBackupDatabase"/> using an existing parent database.
        /// This method is used to create a new backup database based on an existing local database.
        /// </summary>
        /// <param name="dbparent">The parent local database from which to create the new backup database.</param>
        /// <param name="options">The Duplicati options used by the current operation.</param>
        /// <param name="dbnew">An optional existing instance of <see cref="LocalBackupDatabase"/> to reuse. Used when derived classes need to call the base constructor.</param>
        /// <param name="token">The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that when awaited contains a new instance of <see cref="LocalBackupDatabase"/>.</returns>
        public static async Task<LocalBackupDatabase> CreateAsync(LocalDatabase dbparent, Options options, LocalBackupDatabase? dbnew, CancellationToken token)
        {
            dbnew ??= new LocalBackupDatabase();

            dbnew = (LocalBackupDatabase)await CreateLocalDatabaseAsync(dbparent, dbnew, token)
                .ConfigureAwait(false);

            dbnew.m_logQueries = options.ProfileAllDatabaseQueries;
            dbnew.m_storeMetadataContent = options.StoreMetadataContentInDatabase;

            dbnew.m_findblockCommand = await dbnew.Connection.CreateCommandAsync(@"
                SELECT ""ID""
                FROM ""Block""
                WHERE
                    ""Hash"" = @Hash
                    AND ""Size"" = @Size
            ", token)
                .ConfigureAwait(false);

            dbnew.m_findblocksetCommand = await dbnew.Connection.CreateCommandAsync(@"
                SELECT ""ID""
                FROM ""Blockset""
                WHERE
                    ""Fullhash"" = @Fullhash
                    AND ""Length"" = @Length
            ", token)
                .ConfigureAwait(false);

            dbnew.m_findmetadatasetCommand = await dbnew.Connection.CreateCommandAsync(@"
                SELECT ""A"".""ID""
                FROM
                    ""Metadataset"" ""A"",
                    ""BlocksetEntry"" ""B"",
                    ""Block"" ""C""
                WHERE
                    ""A"".""BlocksetID"" = ""B"".""BlocksetID""
                    AND ""B"".""BlockID"" = ""C"".""ID""
                    AND ""C"".""Hash"" = @Hash
                    AND ""C"".""Size"" = @Size
            ", token)
                .ConfigureAwait(false);

            dbnew.m_findfilesetCommand = await dbnew.Connection.CreateCommandAsync(@"
                SELECT ""ID""
                FROM ""FileLookup""
                WHERE
                    ""BlocksetID"" = @BlocksetId
                    AND ""MetadataID"" = @MetadataId
                    AND ""Path"" = @Path
                    AND ""PrefixID"" = @PrefixId
            ", token)
                .ConfigureAwait(false);

            dbnew.m_insertblockCommand = await dbnew.Connection.CreateCommandAsync(@"
                INSERT INTO ""Block"" (
                    ""Hash"",
                    ""VolumeID"",
                    ""Size""
                )
                VALUES (
                    @Hash,
                    @VolumeId,
                    @Size
                );
                SELECT last_insert_rowid();
            ", token)
                .ConfigureAwait(false);

            dbnew.m_insertfileOperationCommand = await dbnew.Connection.CreateCommandAsync(@"
                INSERT INTO ""FilesetEntry"" (
                    ""FilesetID"",
                    ""FileID"",
                    ""Lastmodified""
                )
                VALUES (
                    @FilesetId,
                    @FileId,
                    @LastModified
                )
            ", token)
                .ConfigureAwait(false);

            dbnew.m_insertfileCommand = await dbnew.Connection.CreateCommandAsync(@"
                INSERT INTO ""FileLookup"" (
                    ""PrefixID"",
                    ""Path"",
                    ""BlocksetID"",
                    ""MetadataID""
                )
                VALUES (
                    @PrefixId,
                    @Path,
                    @BlocksetId,
                    @MetadataId
                );
                SELECT last_insert_rowid();
            ", token)
                .ConfigureAwait(false);

            dbnew.m_insertblocksetCommand = await dbnew.Connection.CreateCommandAsync(@"
                INSERT INTO ""Blockset"" (
                    ""Length"",
                    ""FullHash""
                )
                VALUES (
                    @Length,
                    @Fullhash
                );
                SELECT last_insert_rowid();
            ", token)
                .ConfigureAwait(false);

            dbnew.m_insertblocksetentryCommand = await dbnew.Connection.CreateCommandAsync(@"
                INSERT INTO ""BlocksetEntry"" (
                    ""BlocksetID"",
                    ""Index"",
                    ""BlockID""
                )
                SELECT
                    @BlocksetId AS ""A"",
                    @Index AS ""B"",
                    ""ID""
                FROM ""Block""
                WHERE ""Hash"" = @Hash
                AND ""Size"" = @Size
            ", token)
                .ConfigureAwait(false);

            dbnew.m_insertblocklistHashesCommand = await dbnew.Connection.CreateCommandAsync(@"
                INSERT INTO ""BlocklistHash"" (
                    ""BlocksetID"",
                    ""Index"",
                    ""Hash""
                )
                VALUES (
                    @BlocksetId,
                    @Index,
                    @Hash
                )
            ", token)
                .ConfigureAwait(false);

            dbnew.m_insertmetadatasetCommand = await dbnew.Connection.CreateCommandAsync(@"
                INSERT INTO ""Metadataset"" (""BlocksetID"", ""Content"")
                VALUES (@BlocksetId, @Content);
                SELECT last_insert_rowid();
            ", token)
                .ConfigureAwait(false);

            dbnew.m_selectfilelastmodifiedCommand = await dbnew.Connection.CreateCommandAsync(@"
                SELECT
                    ""A"".""ID"",
                    ""B"".""LastModified""
                FROM (
                    SELECT ""ID""
                    FROM ""FileLookup""
                    WHERE ""PrefixID"" = @PrefixId
                    AND ""Path"" = @Path
                ) ""A""
                CROSS JOIN ""FilesetEntry"" ""B""
                WHERE
                    ""A"".""ID"" = ""B"".""FileID""
                    AND ""B"".""FilesetID"" = @FilesetId
            ", token)
                .ConfigureAwait(false);

            dbnew.m_selectfilelastmodifiedWithSizeCommand = await dbnew.Connection.CreateCommandAsync(@"
                SELECT
                    ""C"".""ID"",
                    ""C"".""LastModified"",
                    ""D"".""Length""
                FROM
                    (
                        SELECT
                            ""A"".""ID"",
                            ""B"".""LastModified"",
                            ""A"".""BlocksetID""
                        FROM (
                            SELECT
                                ""ID"",
                                ""BlocksetID""
                            FROM ""FileLookup""
                            WHERE
                                ""PrefixID"" = @PrefixId
                                AND ""Path"" = @Path
                        ) ""A""
                        CROSS JOIN ""FilesetEntry"" ""B""
                        WHERE
                            ""A"".""ID"" = ""B"".""FileID""
                            AND ""B"".""FilesetID"" = @FilesetId
                    ) AS ""C"",
                    ""Blockset"" AS ""D""
                WHERE ""C"".""BlocksetID"" == ""D"".""ID""
            ", token)
                .ConfigureAwait(false);

            dbnew.m_selectfilemetadatahashandsizeCommand = await dbnew.Connection.CreateCommandAsync(@"
                SELECT
                    ""Blockset"".""Length"",
                    ""Blockset"".""FullHash""
                FROM
                    ""Blockset"",
                    ""Metadataset"",
                    ""File""
                WHERE
                    ""File"".""ID"" = @FileId
                    AND ""Blockset"".""ID"" = ""Metadataset"".""BlocksetID""
                    AND ""Metadataset"".""ID"" = ""File"".""MetadataID""
            ", token)
                .ConfigureAwait(false);

            // Experimental toggling of the deleted block cache
            // If the value is less than zero, the lookup is disabled
            // meaning that deleted blocks are never reused (same as 2.1.0.5 and earlier)
            // A value of zero disables the in-memory cache, always using a temporary table
            // Any other value is the size of the in-memory cache
            // If the number of deleted blocks exceed the cache size, a temporary table is used
            var deletedBlockCacheSize = Environment.GetEnvironmentVariable("DUPLICATI_DELETEDBLOCKCACHESIZE");
            if (!long.TryParse(deletedBlockCacheSize, out var deletedBlockCacheSizeLong))
                deletedBlockCacheSizeLong = 10000;

            if (deletedBlockCacheSizeLong >= 0)
            {
                await using var cmd = dbnew.Connection.CreateCommand();
                dbnew.m_tempDeletedBlockTable = $"DeletedBlock-{Library.Utility.Utility.GetHexGuid()}";
                await cmd.SetCommandAndParameters($@"
                    CREATE TEMPORARY TABLE ""{dbnew.m_tempDeletedBlockTable}"" AS
                    SELECT
                        MAX(""ID"") AS ""ID"",
                        ""Hash"",
                        ""Size""
                    FROM ""DeletedBlock""
                    WHERE ""VolumeID"" IN (
                        SELECT ""ID""
                        FROM ""RemoteVolume""
                        WHERE ""State"" NOT IN (@States)
                    )
                    GROUP BY
                        ""Hash"",
                        ""Size""
                ")
                    .ExpandInClauseParameterMssqlite("@States", [
                        RemoteVolumeState.Deleted,
                        RemoteVolumeState.Deleting
                    ])
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                var deletedBlocks = await cmd.ExecuteScalarInt64Async(@$"
                        SELECT COUNT(*)
                        FROM ""{dbnew.m_tempDeletedBlockTable}""
                    ", 0, token)
                    .ConfigureAwait(false);

                // There are no deleted blocks, so we can drop the table
                if (deletedBlocks == 0)
                {
                    await cmd.ExecuteNonQueryAsync($@"DROP TABLE ""{dbnew.m_tempDeletedBlockTable}""", token)
                        .ConfigureAwait(false);
                    dbnew.m_tempDeletedBlockTable = null;

                }
                // The deleted blocks are small enough to fit in memory
                else if (deletedBlocks <= deletedBlockCacheSizeLong)
                {
                    dbnew.m_deletedBlockLookup = new Dictionary<string, Dictionary<long, long>>();
                    cmd.SetCommandAndParameters(@$"
                            SELECT
                                ""ID"",
                                ""Hash"",
                                ""Size""
                            FROM ""{dbnew.m_tempDeletedBlockTable}""
                        ")
                        .ConfigureAwait(false);

                    await using (var reader = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false))
                        while (await reader.ReadAsync(token).ConfigureAwait(false))
                        {
                            var id = reader.ConvertValueToInt64(0);
                            var hash = reader.ConvertValueToString(1) ?? throw new Exception("Hash is null");
                            var size = reader.ConvertValueToInt64(2);

                            if (!dbnew.m_deletedBlockLookup.TryGetValue(hash, out var sizes))
                                dbnew.m_deletedBlockLookup[hash] = sizes = new Dictionary<long, long>();
                            sizes[size] = id;
                        }

                    await cmd.ExecuteNonQueryAsync($@"DROP TABLE ""{dbnew.m_tempDeletedBlockTable}""", token)
                        .ConfigureAwait(false);
                    dbnew.m_tempDeletedBlockTable = null;
                }
                // The deleted blocks are too large to fit in memory, so we use a temporary table
                else
                {
                    await cmd.ExecuteNonQueryAsync($@"
                        CREATE UNIQUE INDEX ""unique_{dbnew.m_tempDeletedBlockTable}""
                        ON ""{dbnew.m_tempDeletedBlockTable}"" (
                            ""Hash"",
                            ""Size""
                        )
                    ", token)
                        .ConfigureAwait(false);

                    dbnew.m_findindeletedCommand = await dbnew.Connection.CreateCommandAsync($@"
                        SELECT ""ID""
                        FROM ""{dbnew.m_tempDeletedBlockTable}""
                        WHERE
                            ""Hash"" = @Hash
                            AND ""Size"" = @Size
                    ", token)
                        .ConfigureAwait(false);

                    dbnew.m_moveblockfromdeletedCommand = await dbnew.Connection.CreateCommandAsync(@$"
                        INSERT INTO ""Block"" (
                            ""Hash"",
                            ""Size"",
                            ""VolumeID""
                        )
                        SELECT
                            ""Hash"",
                            ""Size"",
                            ""VolumeID""
                        FROM ""DeletedBlock""
                        WHERE ""ID"" = @DeletedBlockId LIMIT 1;

                        DELETE FROM ""DeletedBlock""
                        WHERE ""ID"" = @DeletedBlockId;

                        DELETE FROM ""{dbnew.m_tempDeletedBlockTable}""
                        WHERE ""ID"" = @DeletedBlockId;

                        SELECT last_insert_rowid()
                    ", token)
                        .ConfigureAwait(false);

                }

                if (deletedBlocks > 0)
                {
                    dbnew.m_moveblockfromdeletedCommand = await dbnew.m_connection.CreateCommandAsync(@$"
                        INSERT INTO ""Block"" (
                            ""Hash"",
                            ""Size"",
                            ""VolumeID""
                        )
                        SELECT
                            ""Hash"",
                            ""Size"",
                            ""VolumeID""
                        FROM ""DeletedBlock""
                        WHERE ""ID"" = @DeletedBlockId LIMIT 1;

                        DELETE FROM ""DeletedBlock""
                        WHERE ""ID"" = @DeletedBlockId;

                        SELECT last_insert_rowid()
                    ", token)
                        .ConfigureAwait(false);
                }
            }

            // Allow users to test on real-world data
            // to get feedback on potential performance
            int.TryParse(Environment.GetEnvironmentVariable("TEST_QUERY_VERSION"), out var testqueryversion);

            if (testqueryversion != 0)
                Logging.Log.WriteWarningMessage(LOGTAG, "TestFileQuery", null, "Using performance test query version {0} as the TEST_QUERY_VERSION environment variable is set", testqueryversion);

            // The original query (v==1) finds the most recent entry of the file in question,
            // but it requires some large joins to extract the required information.
            // To speed it up, we use a slightly simpler approach that only looks at the
            // previous fileset, and uses information here.
            // If there is a case where a file is sometimes there and sometimes not
            // (i.e. filter file, remove filter) we will not find the file.
            // We currently use this faster version,
            // but allow users to switch back via an environment variable
            // such that we can get performance feedback

            string findQuery;
            switch (testqueryversion)
            {
                // The query used in Duplicati until 2.0.3.9
                case 1:
                    findQuery = @"
                        SELECT
                            ""FileLookup"".""ID"" AS ""FileID"",
                            ""FilesetEntry"".""Lastmodified"",
                            ""FileBlockset"".""Length"",
                            ""MetaBlockset"".""Fullhash"" AS ""Metahash"",
                            ""MetaBlockset"".""Length"" AS ""Metasize""
                        FROM
                            ""FileLookup"",
                            ""FilesetEntry"",
                            ""Fileset"",
                            ""Blockset"" ""FileBlockset"",
                            ""Metadataset"",
                            ""Blockset"" ""MetaBlockset""
                        WHERE
                            ""FileLookup"".""PrefixID"" = @PrefixId
                            AND ""FileLookup"".""Path"" = @Path
                            AND ""FilesetEntry"".""FileID"" = ""FileLookup"".""ID""
                            AND ""Fileset"".""ID"" = ""FilesetEntry"".""FilesetID""
                            AND ""FileBlockset"".""ID"" = ""FileLookup"".""BlocksetID""
                            AND ""Metadataset"".""ID"" = ""FileLookup"".""MetadataID""
                            AND ""MetaBlockset"".""ID"" = ""Metadataset"".""BlocksetID""
                            AND @FilesetId IS NOT NULL
                        ORDER BY ""Fileset"".""Timestamp"" DESC
                        LIMIT 1
                    ";
                    break;

                // The fastest reported query in Duplicati 2.0.3.10, but with "LIMIT 1" added
                default:
                case 2:
                    var getLastFileEntryForPath = @"
                        SELECT
                            ""A"".""ID"",
                            ""B"".""LastModified"",
                            ""A"".""BlocksetID"",
                            ""A"".""MetadataID""
                        FROM (
                            SELECT
                                ""ID"",
                                ""BlocksetID"",
                                ""MetadataID""
                            FROM ""FileLookup""
                            WHERE
                                ""PrefixID"" = @PrefixId
                                AND ""Path"" = @Path
                        ) ""A""
                        CROSS JOIN ""FilesetEntry"" ""B""
                        WHERE
                            ""A"".""ID"" = ""B"".""FileID""
                            AND ""B"".""FilesetID"" = @FilesetId
                    ";

                    findQuery = $@"
                        SELECT
                            ""C"".""ID"" AS ""FileID"",
                            ""C"".""LastModified"",
                            ""D"".""Length"",
                            ""E"".""FullHash"" as ""Metahash"",
                            ""E"".""Length"" AS ""Metasize""
                        FROM
                            ({getLastFileEntryForPath}) AS ""C"",
                            ""Blockset"" AS ""D"",
                            ""Blockset"" AS ""E"",
                            ""Metadataset"" ""F""
                        WHERE
                            ""C"".""BlocksetID"" == ""D"".""ID""
                            AND ""C"".""MetadataID"" == ""F"".""ID""
                            AND ""F"".""BlocksetID"" = ""E"".""ID""
                        LIMIT 1
                    ";
                    break;

                // Potentially faster query: https://forum.duplicati.com/t/release-2-0-3-10-canary-2018-08-30/4497/25
                case 3:
                    findQuery = @"
                        SELECT
                            ""FileLookup"".""ID"" as ""FileID"",
                            ""FilesetEntry"".""Lastmodified"",
                            ""FileBlockset"".""Length"",
                            ""MetaBlockset"".""FullHash"" AS ""Metahash"",
                            ""MetaBlockset"".""Length"" as ""Metasize""
                        FROM ""FilesetEntry""
                        INNER JOIN ""Fileset""
                            ON (""FileSet"".""ID"" = ""FilesetEntry"".FilesetID)
                        INNER JOIN ""FileLookup""
                            ON (""FileLookup"".""ID"" = ""FilesetEntry"".""FileID"")
                        INNER JOIN ""Metadataset""
                            ON (""Metadataset"".""ID"" = ""FileLookup"".""MetadataID"")
                        INNER JOIN Blockset AS ""MetaBlockset""
                            ON (""MetaBlockset"".""ID"" = ""Metadataset"".""BlocksetID"")
                        LEFT JOIN Blockset AS ""FileBlockset""
                            ON (""FileBlockset"".""ID"" = ""FileLookup"".""BlocksetID"")
                        WHERE
                            ""FileLookup"".""PrefixID"" = @PrefixId
                            AND ""FileLookup"".""Path"" = @Path
                            AND FilesetID = @FilesetId
                        LIMIT 1
                    ";
                    break;

                // The slow query used in Duplicati 2.0.3.10, but with "LIMIT 1" added
                case 4:
                    findQuery = @"
                        SELECT
                            ""FileLookup"".""ID"" AS ""FileID"",
                            ""FilesetEntry"".""Lastmodified"",
                            ""FileBlockset"".""Length"",
                            ""MetaBlockset"".""Fullhash"" AS ""Metahash"",
                            ""MetaBlockset"".""Length"" AS ""Metasize""
                        FROM
                            ""FileLookup"",
                            ""FilesetEntry"",
                            ""Fileset"",
                            ""Blockset"" ""FileBlockset"",
                            ""Metadataset"",
                            ""Blockset"" ""MetaBlockset""
                        WHERE
                            ""FileLookup"".""PrefixID"" = @PrefixId
                            AND ""FileLookup"".""Path"" = @Path
                            AND ""Fileset"".""ID"" = @FilesetId
                            AND ""FilesetEntry"".""FileID"" = ""FileLookup"".""ID""
                            AND ""Fileset"".""ID"" = ""FilesetEntry"".""FilesetID""
                            AND ""FileBlockset"".""ID"" = ""FileLookup"".""BlocksetID""
                            AND ""Metadataset"".""ID"" = ""FileLookup"".""MetadataID""
                            AND ""MetaBlockset"".""ID"" = ""Metadataset"".""BlocksetID""
                        LIMIT 1
                    ";
                    break;

            }

            dbnew.m_findfileCommand = dbnew.m_connection.CreateCommand(findQuery);

            // The same rows as the default query for a single file, for every file in a folder
            if (testqueryversion == 0 || testqueryversion == 2)
                dbnew.m_findfilesInPrefixCommand = dbnew.m_connection.CreateCommand(@"
                    SELECT
                        ""A"".""Path"",
                        ""A"".""ID"" AS ""FileID"",
                        ""B"".""LastModified"",
                        ""D"".""Length"",
                        ""E"".""FullHash"" AS ""Metahash"",
                        ""E"".""Length"" AS ""Metasize""
                    FROM (
                        SELECT
                            ""ID"",
                            ""Path"",
                            ""BlocksetID"",
                            ""MetadataID""
                        FROM ""FileLookup""
                        WHERE ""PrefixID"" = @PrefixId
                    ) ""A""
                    CROSS JOIN ""FilesetEntry"" ""B"",
                        ""Blockset"" ""D"",
                        ""Metadataset"" ""F"",
                        ""Blockset"" ""E""
                    WHERE
                        ""A"".""ID"" = ""B"".""FileID""
                        AND ""B"".""FilesetID"" = @FilesetId
                        AND ""A"".""BlocksetID"" == ""D"".""ID""
                        AND ""A"".""MetadataID"" == ""F"".""ID""
                        AND ""F"".""BlocksetID"" = ""E"".""ID""
                    LIMIT @Limit
                ");

            dbnew.m_selectfileHashCommand = dbnew.m_connection.CreateCommand(@"
                SELECT ""Blockset"".""Fullhash""
                FROM
                    ""Blockset"",
                    ""FileLookup""
                WHERE
                    ""Blockset"".""ID"" = ""FileLookup"".""BlocksetID""
                    AND ""FileLookup"".""ID"" = @FileId
            ");

            dbnew.m_getfirstfilesetwithblockinblockset = dbnew.m_connection.CreateCommand(@"
                SELECT MIN(""FilesetEntry"".""FilesetID"")
                FROM ""FilesetEntry""
                WHERE  ""FilesetEntry"".""FileID"" IN (
                    SELECT ""File"".""ID""
                    FROM ""File""
                    WHERE ""File"".""BlocksetID"" IN(
                        SELECT ""BlocklistHash"".""BlocksetID""
                        FROM ""BlocklistHash""
                        WHERE ""BlocklistHash"".""Hash"" = @Hash
                    )
                )
            ");

            dbnew.m_blocklistHashes = new HashSet<string>();

            return dbnew;
        }

        /// <summary>
        /// Probes to see if a block already exists.
        /// </summary>
        /// <param name="key">The block key.</param>
        /// <param name="size">The size of the block.</param>
        /// <param name="token">The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that when awaited contains true if the block should be added to the current output.</returns>
        public async Task<long> FindBlockIDAsync(string key, long size, CancellationToken token)
        {
            return await m_findblockCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@Hash", key)
                .SetParameterValue("@Size", size)
                .ExecuteScalarInt64PerformanceSensitiveAsync(m_logQueries, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a block to the local database, returning a value indicating if the value presents a new block.
        /// </summary>
        /// <param name="key">The block key.</param>
        /// <param name="size">The size of the block.</param>
        /// <param name="volumeid">The ID of the volume to which the block belongs.</param>
        /// <param name="token">The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A taskt that when awaited contains true if the block should be added to the current output.</returns>
        public async Task<bool> AddBlockAsync(string key, long size, long volumeid, CancellationToken token)
        {
            var r = await FindBlockIDAsync(key, size, token).ConfigureAwait(false);
            if (r == -1L)
            {
                if (m_moveblockfromdeletedCommand != null)
                {
                    if (m_deletedBlockLookup != null)
                    {
                        if (m_deletedBlockLookup.TryGetValue(key, out var sizes))
                            if (sizes.TryGetValue(size, out var id))
                            {
                                await m_moveblockfromdeletedCommand
                                    .SetTransaction(m_rtr)
                                    .SetParameterValue("@DeletedBlockId", id)
                                    .ExecuteNonQueryPerformanceSensitiveAsync(m_logQueries, token)
                                    .ConfigureAwait(false);

                                sizes.Remove(size);
                                if (sizes.Count == 0)
                                    m_deletedBlockLookup.Remove(key);
                                return false;
                            }
                    }
                    else if (m_findindeletedCommand != null)
                    {
                        // No transaction on the temporary table
                        var id = await m_findindeletedCommand
                            .SetTransaction(m_rtr)
                            .SetParameterValue("@Hash", key)
                            .SetParameterValue("@Size", size)
                            .ExecuteScalarInt64PerformanceSensitiveAsync(m_logQueries, token)
                            .ConfigureAwait(false);

                        if (id != -1)
                        {
                            var c = await m_moveblockfromdeletedCommand
                                .SetTransaction(m_rtr)
                                .SetParameterValue("@DeletedBlockId", id)
                                .ExecuteNonQueryPerformanceSensitiveAsync(m_logQueries, token)
                                .ConfigureAwait(false);

                            if (c != 2)
                                throw new Exception($"Failed to move block {key} with size {size}, result count: {c}");

                            // We do not clean up the temporary table, as the regular block lookup should now find it
                            return false;
                        }
                    }
                }

                var ins = await m_insertblockCommand
                    .SetTransaction(m_rtr)
                    .SetParameterValue("@Hash", key)
                    .SetParameterValue("@VolumeId", volumeid)
                    .SetParameterValue("@Size", size)
                    .ExecuteNonQueryPerformanceSensitiveAsync(m_logQueries, token)
                    .ConfigureAwait(false);

                if (ins != 1)
                    throw new Exception($"Failed to insert block {key} with size {size}, result count: {ins}");

                return true;
            }
            else
            {
                //Update lookup cache if required
                return false;
            }
        }


        /// <summary>
        /// Adds a blockset to the database, returns a value indicating if the blockset is new.
        /// </summary>
        /// <param name="filehash">The hash of the blockset.</param>
        /// <param name="size">The size of the blockset.</param>
        /// <param name="blocksize">The size of the blocks in the blockset.</param>
        /// <param name="hashes">The list of hashes.</param>
        /// <param name="blocklistHashes">The list of hashes for the blocklist, or null if no blocklist is used.</param>
        /// <param name="token"> The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that when awaited contains a tuple with the first value indicating whether the blockset was created, and the second value being the blockset ID.</returns>
        public async Task<(bool, long)> AddBlocksetAsync(string filehash, long size, int blocksize, IEnumerable<string> hashes, IEnumerable<string> blocklistHashes, CancellationToken token)
        {
            long blocksetid = await m_findblocksetCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@Fullhash", filehash)
                .SetParameterValue("@Length", size)
                .ExecuteScalarInt64PerformanceSensitiveAsync(m_logQueries, token)
                .ConfigureAwait(false);

            if (blocksetid != -1)
                return (false, blocksetid); //Found it

            blocksetid = await m_insertblocksetCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@Length", size)
                .SetParameterValue("@Fullhash", filehash)
                .ExecuteScalarInt64PerformanceSensitiveAsync(m_logQueries, token)
                .ConfigureAwait(false);

            try
            {
                await AddBlocksetEntriesAsync(blocksetid, filehash, size, blocksize, hashes, blocklistHashes, token).ConfigureAwait(false);
            }
            catch
            {
                // The transaction is shared with the other files, so the next commit would keep a
                // blockset without its blocks, and every later backup and repair would stop at it
                await RemoveUnfinishedBlocksetAsync(blocksetid).ConfigureAwait(false);
                throw;
            }

            return (true, blocksetid);
        }

        /// <summary>
        /// Adds the blocklist hashes and the blocks of a blockset that has just been added.
        /// </summary>
        /// <param name="blocksetid">The ID of the blockset.</param>
        /// <param name="filehash">The hash of the blockset.</param>
        /// <param name="size">The size of the blockset.</param>
        /// <param name="blocksize">The size of the blocks in the blockset.</param>
        /// <param name="hashes">The list of hashes.</param>
        /// <param name="blocklistHashes">The list of hashes for the blocklist, or null if no blocklist is used.</param>
        /// <param name="token">The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that completes when the rows are added.</returns>
        private async Task AddBlocksetEntriesAsync(long blocksetid, string filehash, long size, int blocksize, IEnumerable<string> hashes, IEnumerable<string> blocklistHashes, CancellationToken token)
        {
            long ix = 0;
            if (blocklistHashes != null)
            {
                m_insertblocklistHashesCommand
                    .SetTransaction(m_rtr)
                    .SetParameterValue("@BlocksetId", blocksetid);

                foreach (var bh in blocklistHashes)
                {
                    var c = await m_insertblocklistHashesCommand
                        .SetParameterValue("@Index", ix)
                        .SetParameterValue("@Hash", bh)
                        .ExecuteNonQueryPerformanceSensitiveAsync(m_logQueries, token)
                        .ConfigureAwait(false);

                    if (c != 1)
                        throw new Exception($"Failed to insert blocklist hash {bh} for blockset {blocksetid}, result count: {c}");

                    ix++;
                }
            }

            m_insertblocksetentryCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@BlocksetId", blocksetid);

            ix = 0;
            long remainsize = size;
            foreach (var h in hashes)
            {
                var exsize = remainsize < blocksize ? remainsize : blocksize;
                var c = await m_insertblocksetentryCommand
                    .SetParameterValue("@Index", ix)
                    .SetParameterValue("@Hash", h)
                    .SetParameterValue("@Size", exsize)
                    .ExecuteNonQueryPerformanceSensitiveAsync(m_logQueries, token)
                    .ConfigureAwait(false);

                if (c != 1)
                {
                    Logging.Log.WriteErrorMessage(LOGTAG, "CheckingErrorsForIssue1400", null, "Checking errors, related to #1400. Unexpected result count: {0}, expected {1}, hash: {2}, size: {3}, blocksetid: {4}, ix: {5}, fullhash: {6}, fullsize: {7}", c, 1, h, exsize, blocksetid, ix, filehash, size);
                    await using (var cmd = m_connection.CreateCommand(m_rtr))
                    {
                        var bid = await cmd.SetCommandAndParameters(@"
                            SELECT ""ID""
                            FROM ""Block""
                            WHERE ""Hash"" = @Hash
                        ")
                            .SetParameterValue("@Hash", h)
                            .ExecuteScalarInt64Async(-1, token)
                            .ConfigureAwait(false);

                        if (bid == -1)
                            throw new Exception($"Could not find any blocks with the given hash: {h}");

                        cmd.SetCommandAndParameters(@"
                            SELECT ""Size""
                            FROM ""Block""
                            WHERE ""Hash"" = @Hash
                        ")
                            .SetParameterValue("@Hash", h);

                        await foreach (var rd in cmd.ExecuteReaderEnumerableAsync(token).ConfigureAwait(false))
                            Logging.Log.WriteErrorMessage(LOGTAG, "FoundIssue1400Error", null, "Found block with ID {0} and hash {1} and size {2}", bid, h, rd.ConvertValueToInt64(0, -1));
                    }

                    throw new Exception($"Unexpected result count: {c}, expected {1}, check log for more messages");
                }

                ix++;
                remainsize -= blocksize;
            }
        }

        /// <summary>
        /// Removes a blockset that could not be added in full, with the rows that were added for it.
        /// </summary>
        /// <param name="blocksetid">The ID of the blockset.</param>
        /// <returns>A task that completes when the rows are removed.</returns>
        private async Task RemoveUnfinishedBlocksetAsync(long blocksetid)
        {
            try
            {
                // Not cancelled, as the failure can be a cancellation
                await using var cmd = m_connection.CreateCommand(m_rtr);
                foreach (var (table, column) in new[] { ("BlocksetEntry", "BlocksetID"), ("BlocklistHash", "BlocksetID"), ("Blockset", "ID") })
                    await cmd.SetCommandAndParameters($@"
                        DELETE FROM ""{table}""
                        WHERE ""{column}"" = @BlocksetId
                    ")
                        .SetParameterValue("@BlocksetId", blocksetid)
                        .ExecuteNonQueryAsync(true, CancellationToken.None)
                        .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "UnfinishedBlocksetNotRemoved", ex, "Failed to remove the blockset {0} that could not be added, run repair to remove it if the next backup reports blocksets with no associated blocks: {1}", blocksetid, ex.Message);
            }
        }

        /// <summary>
        /// Gets the metadataset ID from the filehash.
        /// </summary>
        /// <param name="filehash">The metadata hash.</param>
        /// <param name="size">The size of the metadata.</param>
        /// <param name="token"> The cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains a tuple with the first value indicating if the metadataset was found, and the second value being the metadataset ID.</returns>
        public async Task<(bool, long)> GetMetadatasetIDAsync(string filehash, long size, CancellationToken token)
        {
            long metadataid;

            if (size > 0)
            {
                metadataid = await m_findmetadatasetCommand
                    .SetTransaction(m_rtr)
                    .SetParameterValue("@Hash", filehash)
                    .SetParameterValue("@Size", size)
                    .ExecuteScalarInt64PerformanceSensitiveAsync(m_logQueries, token)
                    .ConfigureAwait(false);

                return (metadataid != -1, metadataid);
            }

            metadataid = -2;
            return (false, metadataid);
        }

        /// <summary>
        /// Adds a metadata set to the database, and returns a tuple indicating if the record was new and the ID of the metadata set.
        /// </summary>
        /// <param name="filehash">The metadata hash.</param>
        /// <param name="size">The size of the metadata.</param>
        /// <param name="blocksetid">The id of the blockset to add.</param>
        /// <param name="metahash">The metahash object.</param>
        /// <param name="token"> The cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains a tuple with the first value indicating if the metadata set was added, and the second value being the metadata ID.</returns>
        public async Task<(bool, long)> AddMetadatasetAsync(string filehash, long size, long blocksetid, IMetahash metahash, CancellationToken token)
        {
            var (metadatafound, metadataid) = await GetMetadatasetIDAsync(filehash, size, token)
                .ConfigureAwait(false);
            if (metadatafound)
                return (false, metadataid);

            metadataid = await m_insertmetadatasetCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@BlocksetId", blocksetid)
                .SetParameterValue("@Content", m_storeMetadataContent ? Library.Utility.Utility.GetStringWithoutBOM(metahash.Blob) : null)
                .ExecuteScalarInt64PerformanceSensitiveAsync(m_logQueries, token)
                .ConfigureAwait(false);

            return (true, metadataid);
        }

        /// <summary>
        /// Adds a file record to the database.
        /// </summary>
        /// <param name="pathprefixid">The path prefix ID.</param>
        /// <param name="filename">The path to the file.</param>
        /// <param name="lastmodified">The time the file was modified.</param>
        /// <param name="blocksetID">The ID of the hashkey for the file.</param>
        /// <param name="metadataID">The ID for the metadata.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the file is added.</returns>
        public async Task AddFileAsync(long pathprefixid, string filename, DateTime lastmodified, long blocksetID, long metadataID, CancellationToken token)
        {
            var fileidobj = await m_findfilesetCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@BlocksetId", blocksetID)
                .SetParameterValue("@MetadataId", metadataID)
                .SetParameterValue("@Path", filename)
                .SetParameterValue("@PrefixId", pathprefixid)
                .ExecuteScalarInt64PerformanceSensitiveAsync(m_logQueries, token)
                .ConfigureAwait(false);

            if (fileidobj == -1)
            {
                fileidobj = await m_insertfileCommand.SetTransaction(m_rtr)
                    .SetParameterValue("@PrefixId", pathprefixid)
                    .SetParameterValue("@Path", filename)
                    .SetParameterValue("@BlocksetId", blocksetID)
                    .SetParameterValue("@MetadataId", metadataID)
                    .ExecuteScalarInt64PerformanceSensitiveAsync(m_logQueries, token)
                    .ConfigureAwait(false);
            }

            await AddKnownFileAsync(fileidobj, lastmodified, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a file record to the database.
        /// </summary>
        /// <param name="filename">The path to the file.</param>
        /// <param name="lastmodified">The time the file was modified.</param>
        /// <param name="blocksetID">The ID of the hashkey for the file.</param>
        /// <param name="metadataID">The ID for the metadata.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the file is added.</returns>
        public async Task AddFileAsync(string filename, DateTime lastmodified, long blocksetID, long metadataID, CancellationToken token)
        {
            var split = SplitIntoPrefixAndName(filename);

            await AddFileAsync(
                await GetOrCreatePathPrefixAsync(split.Key, token).ConfigureAwait(false),
                split.Value,
                lastmodified,
                blocksetID,
                metadataID,
                token
            )
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a known file to the fileset.
        /// </summary>
        /// <param name="fileid">Id of the file.</param>
        /// <param name="lastmodified">The time the file was modified.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the file is added.</returns>
        public async Task AddKnownFileAsync(long fileid, DateTime lastmodified, CancellationToken token)
        {
            await m_insertfileOperationCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@FilesetId", m_filesetId)
                .SetParameterValue("@FileId", fileid)
                .SetParameterValue("@LastModified", lastmodified.ToUniversalTime().Ticks)
                .ExecuteNonQueryPerformanceSensitiveAsync(m_logQueries, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Adds a directory entry to the fileset.
        /// </summary>
        /// <param name="path">The path to the directory.</param>
        /// <param name="metadataID">The ID for the metadata.</param>
        /// <param name="lastmodified">The time the directory was modified.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the directory entry is added.</returns>
        public Task AddDirectoryEntryAsync(string path, long metadataID, DateTime lastmodified, CancellationToken token)
            => AddFileAsync(path, lastmodified, FOLDER_BLOCKSET_ID, metadataID, token);

        /// <summary>
        /// Adds a symlink entry to the fileset.
        /// </summary>
        /// <param name="path">The path to the symlink.</param>
        /// <param name="metadataID">The ID for the metadata.</param>
        /// <param name="lastmodified">The time the symlink was modified.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the symlink entry is added.</returns>
        public Task AddSymlinkEntryAsync(string path, long metadataID, DateTime lastmodified, CancellationToken token)
            => AddFileAsync(path, lastmodified, SYMLINK_BLOCKSET_ID, metadataID, token);

        /// <summary>
        /// Gets the ID, last modified time and size of a file in the fileset.
        /// </summary>
        /// <param name="prefixid">The ID of the path prefix.</param>
        /// <param name="path">The path to the file.</param>
        /// <param name="filesetid">The ID of the fileset.</param>
        /// <param name="includeLength">Whether to include the file length in the result.</param>
        /// <param name="token">The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that when awaited contains a tuple with the file ID, last modified time, and file length.</returns>
        public async Task<(long, DateTime, long)> GetFileLastModifiedAsync(long prefixid, string path, long filesetid, bool includeLength, CancellationToken token)
        {
            DateTime oldModified;
            long length;
            if (includeLength)
            {
                m_selectfilelastmodifiedWithSizeCommand
                    .SetTransaction(m_rtr)
                    .SetParameterValue("@PrefixId", prefixid)
                    .SetParameterValue("@Path", path)
                    .SetParameterValue("@FilesetId", filesetid);

                await using var rd = await m_selectfilelastmodifiedWithSizeCommand.ExecuteReaderAsync(m_logQueries, token).ConfigureAwait(false);
                if (await rd.ReadAsync(token).ConfigureAwait(false))
                {
                    oldModified = new DateTime(rd.ConvertValueToInt64(1), DateTimeKind.Utc);
                    length = rd.ConvertValueToInt64(2);
                    return (rd.ConvertValueToInt64(0), oldModified, length);
                }
            }
            else
            {
                m_selectfilelastmodifiedCommand.SetTransaction(m_rtr)
                    .SetParameterValue("@PrefixId", prefixid)
                    .SetParameterValue("@Path", path)
                    .SetParameterValue("@FilesetId", filesetid);

                await using var rd = await m_selectfilelastmodifiedCommand.ExecuteReaderAsync(m_logQueries, token).ConfigureAwait(false);
                if (await rd.ReadAsync(token).ConfigureAwait(false))
                {
                    length = -1;
                    oldModified = new DateTime(rd.ConvertValueToInt64(1), DateTimeKind.Utc);
                    return (rd.ConvertValueToInt64(0), oldModified, length);
                }
            }

            oldModified = new DateTime(0, DateTimeKind.Utc);
            length = -1;
            return (-1, oldModified, length);
        }

        /// <summary>
        /// Adds a number of known files to the fileset in one statement, so either all or none are added.
        /// </summary>
        /// <param name="files">The id of each file and the time it was modified.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the files are added.</returns>
        public async Task AddKnownFilesAsync(IReadOnlyList<(long FileId, DateTime LastModified)> files, CancellationToken token)
        {
            if (files.Count == 0)
                return;

            if (!m_insertKnownFilesCommands.TryGetValue(files.Count, out var cmd))
                m_insertKnownFilesCommands[files.Count] = cmd = await m_connection.CreateCommandAsync($@"
                    INSERT INTO ""FilesetEntry"" (
                        ""FilesetID"",
                        ""FileID"",
                        ""Lastmodified""
                    )
                    VALUES {string.Join(", ", Enumerable.Range(0, files.Count).Select(i => $"(@FilesetId, @FileId{i}, @LastModified{i})"))}
                ", token)
                    .ConfigureAwait(false);

            cmd.SetTransaction(m_rtr)
                .SetParameterValue("@FilesetId", m_filesetId);

            for (var i = 0; i < files.Count; i++)
                cmd.SetParameterValue($"@FileId{i}", files[i].FileId)
                    .SetParameterValue($"@LastModified{i}", files[i].LastModified.ToUniversalTime().Ticks);

            await cmd
                .ExecuteNonQueryPerformanceSensitiveAsync(m_logQueries, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the file entries of a fileset for all files in one folder, with the values
        /// <see cref="GetFileEntryAsync"/> gives for each of them.
        /// </summary>
        /// <param name="prefixid">The ID of the path prefix of the folder.</param>
        /// <param name="filesetid">The ID of the fileset.</param>
        /// <param name="limit">The largest number of files to return.</param>
        /// <param name="token">The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that when awaited contains the entries by file name, or <c>null</c> if the folder has more files than the limit or the files have to be looked up one by one.</returns>
        public async Task<Dictionary<string, (long, DateTime, long, string?, long)>?> GetFileEntriesInPrefixAsync(long prefixid, long filesetid, int limit, CancellationToken token)
        {
            if (m_findfilesInPrefixCommand == null)
                return null;

            m_findfilesInPrefixCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@PrefixId", prefixid)
                .SetParameterValue("@FilesetId", filesetid)
                .SetParameterValue("@Limit", limit + 1L);

            var result = new Dictionary<string, (long, DateTime, long, string?, long)>(StringComparer.Ordinal);
            await using var rd = await m_findfilesInPrefixCommand.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false);
            while (await rd.ReadAsync(token).ConfigureAwait(false))
            {
                if (result.Count >= limit)
                    return null;

                var name = rd.ConvertValueToString(0);
                if (name == null)
                    return null;

                // The query for a single file gives one of the rows if a path is there more than once
                result.TryAdd(name, (
                    rd.ConvertValueToInt64(1),
                    new DateTime(rd.ConvertValueToInt64(2), DateTimeKind.Utc),
                    rd.ConvertValueToInt64(3),
                    rd.ConvertValueToString(4),
                    rd.ConvertValueToInt64(5)
                ));
            }

            return result;
        }

        /// <summary>
        /// Gets the file entry for a given path in the fileset.
        /// </summary>
        /// <param name="prefixid">The ID of the path prefix.</param>
        /// <param name="path">The path to the file.</param>
        /// <param name="filesetid">The ID of the fileset.</param>
        /// <param name="token">The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that when awaited contains a tuple with the file ID, last modified time, file size, metadata hash, and metadata size.</returns>
        /// <remarks>
        public async Task<(long, DateTime, long, string?, long)> GetFileEntryAsync(long prefixid, string path, long filesetid, CancellationToken token)
        {
            DateTime oldModified;
            long lastFileSize;
            string? oldMetahash;
            long oldMetasize;

            m_findfileCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@PrefixId", prefixid)
                .SetParameterValue("@Path", path)
                .SetParameterValue("@FilesetId", filesetid);

            await using var rd = await m_findfileCommand.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false);
            if (await rd.ReadAsync(token).ConfigureAwait(false))
            {
                oldModified = new DateTime(rd.ConvertValueToInt64(1), DateTimeKind.Utc);
                lastFileSize = rd.ConvertValueToInt64(2);
                oldMetahash = rd.ConvertValueToString(3);
                oldMetasize = rd.ConvertValueToInt64(4);

                return (
                    rd.ConvertValueToInt64(0),
                    oldModified,
                    lastFileSize,
                    oldMetahash,
                    oldMetasize
                );
            }
            else
            {
                oldModified = new DateTime(0, DateTimeKind.Utc);
                lastFileSize = -1;
                oldMetahash = null;
                oldMetasize = -1;

                return (
                    -1,
                    oldModified,
                    lastFileSize,
                    oldMetahash,
                    oldMetasize
                );
            }
        }

        /// <summary>
        /// Gets the metadata hash and size for a file.
        /// </summary>
        /// <param name="fileid">The ID of the file.</param>
        /// <param name="token">A cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that when awaited contains a tuple with the metadata hash and size, or null if the file does not exist.</returns>
        public async Task<(string MetadataHash, long Size)?> GetMetadataHashAndSizeForFileAsync(long fileid, CancellationToken token)
        {
            m_selectfilemetadatahashandsizeCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@FileId", fileid);

            await using var rd = await m_selectfilemetadatahashandsizeCommand.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false);
            if (await rd.ReadAsync(token).ConfigureAwait(false))
                return (
                    rd.ConvertValueToString(1) ?? throw new InvalidOperationException("Metadata hash is null"),
                    rd.ConvertValueToInt64(0)
                );

            return null;
        }

        /// <summary>
        /// Gets the hash of a file.
        /// </summary>
        /// <param name="fileid">The ID of the file.</param>
        /// <param name="token">The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that when awaited contains the hash of the file, or null if the file does not exist.</returns>
        public async Task<string?> GetFileHashAsync(long fileid, CancellationToken token)
        {
            var r = await m_selectfileHashCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@FileId", fileid)
                .ExecuteScalarAsync(m_logQueries, token)
                .ConfigureAwait(false);

            if (r == null || r == DBNull.Value)
                return null;

            return r.ToString();
        }

        public override void Dispose()
        {
            this.DisposeAsync().AsTask().Await();
        }

        public override async ValueTask DisposeAsync()
        {
            if (!string.IsNullOrWhiteSpace(m_tempDeletedBlockTable))
                try
                {
                    await using (var cmd = m_connection.CreateCommand(m_rtr))
                        await cmd.ExecuteNonQueryAsync($@"DROP TABLE ""{m_tempDeletedBlockTable}""", default)
                            .ConfigureAwait(false);
                    await m_rtr.CommitAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteWarningMessage(LOGTAG, "DropTempTableFailed", ex, "Failed to drop temporary table {0}: {1}", m_tempDeletedBlockTable, ex.Message);
                }

            foreach (var cmd in m_insertKnownFilesCommands.Values)
                await cmd.DisposeAsync().ConfigureAwait(false);
            m_insertKnownFilesCommands.Clear();

            if (m_findfilesInPrefixCommand != null)
                await m_findfilesInPrefixCommand.DisposeAsync().ConfigureAwait(false);
            m_findfilesInPrefixCommand = null;

            await base.DisposeAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the size of the last written DBlock volume.
        /// </summary>
        /// <param name="token"> The cancellation token to monitor for cancellation requests.</param>
        /// <returns>A task that when awaited contains the size of the last written DBlock volume, or -1 if no such volume exists.</returns>
        public async Task<long> GetLastWrittenDBlockVolumeSizeAsync(CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            return await cmd.SetCommandAndParameters(@"
                    SELECT ""Size""
                    FROM ""RemoteVolume""
                    WHERE
                        ""State"" = @State
                        AND ""Type"" = @Type
                    ORDER BY ""ID"" DESC
                    LIMIT 1
                ")
                .SetParameterValue("@State", RemoteVolumeState.Uploaded.ToString())
                .SetParameterValue("@Type", RemoteVolumeType.Blocks.ToString())
                .ExecuteScalarInt64Async(-1, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the ID of the previous fileset based on the operation timestamp and current fileset ID.
        /// </summary>
        /// <param name="cmd">The command to use for the query.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains the ID of the previous fileset, or -1 if no such fileset exists.</returns>
        private async Task<long> GetPreviousFilesetIDAsync(SqliteCommand cmd, CancellationToken token)
        {
            return await GetPreviousFilesetIDAsync(cmd, OperationTimestamp, m_filesetId, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the ID of the previous fileset based on the operation timestamp and current fileset ID.
        /// </summary>
        /// <param name="cmd">The command to use for the query.</param>
        /// <param name="timestamp">The timestamp to use for the query.</param>
        /// <param name="filesetid">The current fileset ID.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains the ID of the previous fileset, or -1 if no such fileset exists.</returns>
        private async Task<long> GetPreviousFilesetIDAsync(SqliteCommand cmd, DateTime timestamp, long filesetid, CancellationToken token)
        {
            return await cmd
                .SetTransaction(m_rtr)
                .SetCommandAndParameters(@"
                    SELECT ""ID""
                    FROM ""Fileset""
                    WHERE
                        ""Timestamp"" < @Timestamp
                        AND ""ID"" != @FilesetId
                    ORDER BY ""Timestamp"" DESC
                ")
                .SetParameterValue("@Timestamp", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(timestamp))
                .SetParameterValue("@FilesetId", filesetid)
                .ExecuteScalarInt64Async(-1, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Gets the count and size of files in the last backup fileset.
        /// </summary>
        /// <param name="lastFilesetId">The ID of the last backup fileset, or a negative value if there is none. The fileset of the
        /// backup that is running is the newest one, and it is still empty, so the caller passes the one before it.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains a tuple with the count of files and the total size of files in the last backup fileset.</returns>
        internal async Task<Tuple<long, long>> GetLastBackupFileCountAndSizeAsync(long lastFilesetId, CancellationToken token)
        {
            if (lastFilesetId < 0)
                return new Tuple<long, long>(0, 0);

            await using var cmd = m_connection.CreateCommand(m_rtr);
            var count = await cmd.SetCommandAndParameters(@"
                SELECT COUNT(*)
                FROM ""FileLookup""
                INNER JOIN ""FilesetEntry""
                    ON ""FileLookup"".""ID"" = ""FilesetEntry"".""FileID""
                WHERE
                    ""FilesetEntry"".""FilesetID"" = @FilesetId
                    AND ""FileLookup"".""BlocksetID"" NOT IN (
                        @FolderBlocksetId,
                        @SymlinkBlocksetId
                    )
            ")
                .SetParameterValue("@FilesetId", lastFilesetId)
                .SetParameterValue("@FolderBlocksetId", FOLDER_BLOCKSET_ID)
                .SetParameterValue("@SymlinkBlocksetId", SYMLINK_BLOCKSET_ID)
                .ExecuteScalarInt64Async(-1, token)
                .ConfigureAwait(false);

            var size = await cmd.SetCommandAndParameters(@"
                    SELECT SUM(""Blockset"".""Length"")
                    FROM
                        ""FileLookup"",
                        ""FilesetEntry"",
                        ""Blockset""
                    WHERE
                        ""FileLookup"".""ID"" = ""FilesetEntry"".""FileID"" AND
                        ""FileLookup"".""BlocksetID"" = ""Blockset"".""ID"" AND
                        ""FilesetEntry"".""FilesetID"" = @FilesetId AND
                        ""FileLookup"".""BlocksetID"" NOT IN (
                            @FolderBlocksetId,
                            @SymlinkBlocksetId
                        )
                    ")
                .SetParameterValue("@FilesetId", lastFilesetId)
                .SetParameterValue("@FolderBlocksetId", FOLDER_BLOCKSET_ID)
                .SetParameterValue("@SymlinkBlocksetId", SYMLINK_BLOCKSET_ID)
                // The sum is null when the fileset holds no files
                .ExecuteScalarInt64Async(0, token)
                .ConfigureAwait(false);

            return new Tuple<long, long>(count, size);
        }

        /// <summary>
        /// Gets the number of files a fileset holds below a folder, and their total size. The
        /// backup uses it to estimate how much of the previous fileset an enumeration that lists
        /// only the changes below the folder carries forward. Folders and symlinks are not counted.
        /// </summary>
        /// <param name="filesetId">The fileset to read, or a negative value if there is none</param>
        /// <param name="folderPath">The folder path, ending with a directory separator</param>
        /// <param name="token">The cancellation token</param>
        /// <returns>The file count and the total size</returns>
        internal async Task<(long Count, long Size)> GetFileCountAndSizeBelowPathAsync(long filesetId, string folderPath, CancellationToken token)
        {
            if (filesetId < 0 || string.IsNullOrEmpty(folderPath))
                return (0, 0);

            // The prefix of every path below the folder starts with the folder path, so the
            // prefixes are read as a range of the prefix index: from the folder path up to,
            // but not including, the folder path with its last character incremented.
            // The joins are CROSS JOINs so the planner starts from that range and probes the
            // other tables by their keys, instead of scanning the whole fileset for each folder
            var upperBound = folderPath[..^1] + (char)(folderPath[^1] + 1);

            await using var cmd = m_connection.CreateCommand(m_rtr);
            await using var reader = await cmd.SetCommandAndParameters(@"
                SELECT COUNT(*), IFNULL(SUM(""Blockset"".""Length""), 0)
                FROM ""PathPrefix""
                CROSS JOIN ""FileLookup""
                    ON ""FileLookup"".""PrefixID"" = ""PathPrefix"".""ID""
                CROSS JOIN ""FilesetEntry""
                    ON ""FilesetEntry"".""FileID"" = ""FileLookup"".""ID""
                CROSS JOIN ""Blockset""
                    ON ""Blockset"".""ID"" = ""FileLookup"".""BlocksetID""
                WHERE
                    ""PathPrefix"".""Prefix"" >= @Prefix
                    AND ""PathPrefix"".""Prefix"" < @UpperBound
                    AND ""FilesetEntry"".""FilesetID"" = @FilesetId
            ")
                .SetParameterValue("@Prefix", folderPath)
                .SetParameterValue("@UpperBound", upperBound)
                .SetParameterValue("@FilesetId", filesetId)
                .ExecuteReaderAsync(m_logQueries, token)
                .ConfigureAwait(false);

            if (!await reader.ReadAsync(token).ConfigureAwait(false))
                return (0, 0);

            return (reader.ConvertValueToInt64(0), reader.ConvertValueToInt64(1));
        }

        /// <summary>
        /// Updates the change statistics for the current fileset based on the results of a backup operation.
        /// </summary>
        /// <param name="results">The results of the backup operation.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the change statistics are updated.</returns>
        internal async Task UpdateChangeStatisticsAsync(BackupResults results, CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            var prevFileSetId = await GetPreviousFilesetIDAsync(cmd, token)
                .ConfigureAwait(false);
            await ChangeStatistics.UpdateChangeStatisticsAsync(cmd, results, m_filesetId, prevFileSetId, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Counts the files of the last full fileset before the current one, and those of them that have
        /// other content in the current fileset or are not in it. A partial fileset is passed over, as it can
        /// already have the changes. Unlike <see cref="BackupResults.ModifiedFiles"/>, files where only
        /// the metadata has changed are not counted.
        /// </summary>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>The number of files in the last full fileset, and how many of them have new content and are gone.</returns>
        internal async Task<(long Previous, long Changed, long Deleted)> CountChangedContentAsync(CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            var previousFilesetId = await cmd
                .SetCommandAndParameters(@"
                    SELECT ""ID""
                    FROM ""Fileset""
                    WHERE
                        ""Timestamp"" < @Timestamp
                        AND ""ID"" != @FilesetId
                        AND ""IsFullBackup"" = @IsFullBackup
                    ORDER BY ""Timestamp"" DESC
                    LIMIT 1
                ")
                .SetParameterValue("@Timestamp", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(OperationTimestamp))
                .SetParameterValue("@FilesetId", m_filesetId)
                .SetParameterValue("@IsFullBackup", BackupType.FULL_BACKUP)
                .ExecuteScalarInt64Async(-1, token)
                .ConfigureAwait(false);
            if (previousFilesetId < 0)
                return (0, 0, 0);

            // An entry that is in both filesets is the same file with the same content,
            // so only the others are looked up by their path
            cmd.SetCommandAndParameters($@"
                SELECT
                    COUNT(*),
                    COALESCE(SUM(""State"" = 1), 0),
                    COALESCE(SUM(""State"" = 2), 0)
                FROM (
                    SELECT
                        CASE
                            WHEN EXISTS (
                                SELECT 1
                                FROM ""FilesetEntry"" ""Same""
                                WHERE
                                    ""Same"".""FilesetID"" = @CurrentFilesetId
                                    AND ""Same"".""FileID"" = ""Old"".""ID""
                            ) THEN 0
                            ELSE COALESCE((
                                SELECT MIN(""New"".""BlocksetID"" IS NOT ""Old"".""BlocksetID"")
                                FROM ""FileLookup"" ""New""
                                JOIN ""FilesetEntry"" ""NewEntry""
                                    ON ""NewEntry"".""FileID"" = ""New"".""ID""
                                WHERE
                                    ""NewEntry"".""FilesetID"" = @CurrentFilesetId
                                    AND ""New"".""PrefixID"" = ""Old"".""PrefixID""
                                    AND ""New"".""Path"" = ""Old"".""Path""
                            ), 2)
                        END AS ""State""
                    FROM ""FilesetEntry"" ""OldEntry""
                    JOIN ""FileLookup"" ""Old""
                        ON ""Old"".""ID"" = ""OldEntry"".""FileID""
                    WHERE
                        ""OldEntry"".""FilesetID"" = @PreviousFilesetId
                        AND ""Old"".""BlocksetID"" != {FOLDER_BLOCKSET_ID}
                        AND ""Old"".""BlocksetID"" != {SYMLINK_BLOCKSET_ID}
                )
            ")
                .SetParameterValue("@CurrentFilesetId", m_filesetId)
                .SetParameterValue("@PreviousFilesetId", previousFilesetId);

            await using var reader = await cmd.ExecuteReaderAsync(true, token)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(token).ConfigureAwait(false))
                return (0, 0, 0);

            return (reader.ConvertValueToInt64(0), reader.ConvertValueToInt64(1), reader.ConvertValueToInt64(2));
        }

        /// <summary>
        /// Populates FilesetEntry table with files from previous fileset, which aren't
        /// yet part of the new fileset, and which aren't on the (optional) list of <c>deleted</c> paths.
        /// </summary>
        /// <param name="deleted">List of deleted paths, or null.</param>"
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the files are appended.</returns>
        public async Task AppendFilesFromPreviousSetAsync(IEnumerable<string>? deleted, CancellationToken token)
        {
            await AppendFilesFromPreviousSetAsync(deleted, m_filesetId, -1, OperationTimestamp, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Finds which of the given paths are in a fileset.
        /// </summary>
        /// <param name="filesetId">The fileset to look in.</param>
        /// <param name="paths">The paths to look for, each listed once.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>The paths that are in the fileset.</returns>
        public async Task<HashSet<string>> GetPathsInFilesetAsync(long filesetId, IEnumerable<string> paths, CancellationToken token)
        {
            var table = $"PathsInFileset-{Library.Utility.Utility.GetHexGuid()}";
            await using var cmd = m_connection.CreateCommand();
            cmd.SetTransaction(m_rtr);
            try
            {
                await cmd
                    .ExecuteNonQueryAsync($@"
                        CREATE TEMPORARY TABLE ""{table}"" (
                            ""FullPath"" TEXT NOT NULL,
                            ""Prefix"" TEXT NOT NULL,
                            ""Path"" TEXT NOT NULL
                        )
                    ", token)
                    .ConfigureAwait(false);

                cmd.SetCommandAndParameters($@"
                    INSERT INTO ""{table}"" (""FullPath"", ""Prefix"", ""Path"")
                    VALUES (@FullPath, @Prefix, @Path)
                ");
                foreach (var path in paths)
                {
                    var split = SplitIntoPrefixAndName(path);
                    await cmd
                        .SetParameterValue("@FullPath", path)
                        .SetParameterValue("@Prefix", split.Key)
                        .SetParameterValue("@Path", split.Value)
                        .ExecuteNonQueryAsync(false, token)
                        .ConfigureAwait(false);
                }

                cmd.SetCommandAndParameters($@"
                        SELECT ""t"".""FullPath""
                        FROM ""{table}"" ""t""
                        WHERE EXISTS (
                            SELECT 1
                            FROM ""PathPrefix"" ""p""
                            INNER JOIN ""FileLookup"" ""fl"" ON ""fl"".""PrefixID"" = ""p"".""ID""
                            INNER JOIN ""FilesetEntry"" ""fe"" ON ""fe"".""FileID"" = ""fl"".""ID""
                            WHERE ""p"".""Prefix"" = ""t"".""Prefix""
                                AND ""fl"".""Path"" = ""t"".""Path""
                                AND ""fe"".""FilesetID"" = @FilesetId
                        )
                    ")
                    .SetParameterValue("@FilesetId", filesetId);

                var found = new HashSet<string>(StringComparer.Ordinal);
                await using (var rd = await cmd.ExecuteReaderAsync(writeLog: true, token).ConfigureAwait(false))
                    while (await rd.ReadAsync(token).ConfigureAwait(false))
                        found.Add(rd.ConvertValueToString(0) ?? "");
                return found;
            }
            finally
            {
                try
                {
                    await cmd
                        .ExecuteNonQueryAsync($@"DROP TABLE IF EXISTS ""{table}""", default)
                        .ConfigureAwait(false);
                }
                catch { /* best-effort cleanup */ }
            }
        }

        /// <summary>
        /// Populates FilesetEntry table with files from previous fileset, which aren't
        /// yet part of the new fileset, and which aren't on the (optional) list of <c>deleted</c> paths.
        /// </summary>
        /// <param name="deleted">List of deleted paths, or null.</param>
        /// <param name="filesetid">Current file-set ID.</param>
        /// <param name="prevId">Source file-set ID.</param>
        /// <param name="timestamp">If <c>filesetid</c> == -1, used to locate previous file-set.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the files are appended.</returns>
        public async Task AppendFilesFromPreviousSetAsync(IEnumerable<string>? deleted, long filesetid, long prevId, DateTime timestamp, CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand();
            await using var cmdDelete = m_connection.CreateCommand();
            long lastFilesetId = prevId < 0
                ? await GetPreviousFilesetIDAsync(cmd, timestamp, filesetid, token)
                    .ConfigureAwait(false)
                : prevId;


            var guid = Library.Utility.Utility.GetHexGuid();
            var skipTable = $"AppendFromPrev-Skip-{guid}";

            try
            {
                // 1. Build the "skip" set: (PrefixID, Path) already in current fileset.
                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        CREATE TEMPORARY TABLE ""{skipTable}"" (
                            ""PrefixID"" INTEGER NOT NULL,
                            ""Path"" TEXT NOT NULL
                        )
                    ")
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        INSERT INTO ""{skipTable}"" (""PrefixID"", ""Path"")
                        SELECT ""fl"".""PrefixID"", ""fl"".""Path""
                        FROM ""FilesetEntry"" ""fe""
                        INNER JOIN ""FileLookup"" ""fl"" ON ""fl"".""ID"" = ""fe"".""FileID""
                        WHERE ""fe"".""FilesetID"" = @CurrentFilesetId
                    ")
                    .SetParameterValue("@CurrentFilesetId", filesetid)
                    .ExecuteNonQueryAsync(m_logQueries, token)
                    .ConfigureAwait(false);

                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        CREATE INDEX ""{skipTable}-idx""
                            ON ""{skipTable}"" (""PrefixID"", ""Path"")
                    ")
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                // 2. Copy the prior-fileset entries that aren't already in the
                //    current fileset (by FileID) and whose path isn't already
                //    represented in the current fileset (by (PrefixID, Path)).
                //    Each entry is copied with the version the prior fileset has.
                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"")
                        SELECT
                            @CurrentFilesetId,
                            ""fe"".""FileID"",
                            ""fe"".""Lastmodified""
                        FROM ""FilesetEntry"" ""fe""
                        INNER JOIN ""FileLookup"" ""fl"" ON ""fl"".""ID"" = ""fe"".""FileID""
                        LEFT JOIN ""FilesetEntry"" ""cur""
                            ON ""cur"".""FilesetID"" = @CurrentFilesetId
                            AND ""cur"".""FileID"" = ""fe"".""FileID""
                        LEFT JOIN ""{skipTable}"" ""sk""
                            ON ""sk"".""PrefixID"" = ""fl"".""PrefixID""
                            AND ""sk"".""Path"" = ""fl"".""Path""
                        WHERE ""fe"".""FilesetID"" = @PreviousFilesetId
                            AND ""cur"".""FileID"" IS NULL
                            AND ""sk"".""PrefixID"" IS NULL
                    ")
                    .SetParameterValue("@CurrentFilesetId", filesetid)
                    .SetParameterValue("@PreviousFilesetId", lastFilesetId)
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await cmd.SetTransaction(m_rtr)
                        .ExecuteNonQueryAsync($@"DROP TABLE IF EXISTS ""{skipTable}""", default)
                        .ConfigureAwait(false);
                }
                catch { /* best-effort cleanup */ }
            }

            if (deleted != null)
            {
                await using var tmplist = await TemporaryDbValueList
                    .CreateAsync(this, deleted, token)
                    .ConfigureAwait(false);

                await (
                    await cmdDelete.SetTransaction(m_rtr)
                        .SetCommandAndParameters(@"
                                DELETE FROM ""FilesetEntry""
                                WHERE
                                    ""FilesetID"" = @FilesetId
                                    AND ""FileID"" IN (
                                        SELECT ""ID""
                                        FROM ""File""
                                        WHERE ""Path"" IN (@Paths)
                                    )
                            ")
                        .SetParameterValue("@FilesetId", filesetid)
                        .ExpandInClauseParameterMssqliteAsync("@Paths", tmplist, token)
                        .ConfigureAwait(false)
                )
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);
            }

            await m_rtr.CommitAsync(token).ConfigureAwait(false);
        }

        /// <summary>
        /// Populates FilesetEntry table with files from previous fileset, which aren't
        /// yet part of the new fileset, and which aren't excluded by the (optional) exclusion
        /// predicate.
        /// </summary>
        /// <param name="exclusionPredicate">Optional exclusion predicate (true = exclude file).</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the files are appended.</returns>
        public async Task AppendFilesFromPreviousSetWithPredicateAsync(Func<string, long, bool> exclusionPredicate, CancellationToken token)
        {
            await AppendFilesFromPreviousSetWithPredicateAsync(exclusionPredicate, m_filesetId, -1, OperationTimestamp, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Populates FilesetEntry table with files from previous fileset, which aren't
        /// yet part of the new fileset, and which aren't excluded by the (optional) exclusion
        /// predicate.
        /// </summary>
        /// <param name="exclusionPredicate">Optional exclusion predicate (true = exclude file)</param>
        /// <param name="fileSetId">Current fileset ID</param>
        /// <param name="prevFileSetId">Source fileset ID</param>
        /// <param name="timestamp">If <c>prevFileSetId</c> == -1, used to locate previous fileset</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the files are appended.</returns>
        public async Task AppendFilesFromPreviousSetWithPredicateAsync(Func<string, long, bool> exclusionPredicate, long fileSetId, long prevFileSetId, DateTime timestamp, CancellationToken token)
        {
            if (exclusionPredicate == null)
            {
                await AppendFilesFromPreviousSetAsync(null, fileSetId, prevFileSetId, timestamp, token)
                    .ConfigureAwait(false);
                return;
            }

            await using var cmd = m_connection.CreateCommand();
            await using var cmdDelete = m_connection.CreateCommand();
            long lastFilesetId = prevFileSetId < 0 ?
                await GetPreviousFilesetIDAsync(cmd, timestamp, fileSetId, token)
                    .ConfigureAwait(false)
                :
                prevFileSetId;

            // copy entries from previous file set into a temporary table, except those file IDs already added by the current backup
            var tempFileSetTable = $"FilesetEntry-{Library.Utility.Utility.GetHexGuid()}";
            await cmd
                .SetTransaction(m_rtr)
                .SetCommandAndParameters($@"
                        CREATE TEMPORARY TABLE ""{tempFileSetTable}"" AS
                        SELECT
                            ""FileID"",
                            ""Lastmodified""
                        FROM (
                            SELECT DISTINCT
                                ""FilesetID"",
                                ""FileID"",
                                ""Lastmodified""
                            FROM ""FilesetEntry""
                            WHERE
                                ""FilesetID"" = @PreviousFilesetId
                                AND ""FileID"" NOT IN (
                                    SELECT ""FileID""
                                    FROM ""FilesetEntry""
                                    WHERE ""FilesetID"" = @CurrentFilesetId
                                )
                        )
                    ")
                .SetParameterValue("@PreviousFilesetId", lastFilesetId)
                .SetParameterValue("@CurrentFilesetId", fileSetId)
                .ExecuteNonQueryAsync(true, token)
                .ConfigureAwait(false);

            // The entries are removed one file at a time below, and without an index every
            // removal reads the whole table, which makes the removal quadratic in the file count
            await cmd.SetTransaction(m_rtr)
                .SetCommandAndParameters($@"
                    CREATE INDEX ""{tempFileSetTable}-idx""
                        ON ""{tempFileSetTable}"" (""FileID"")
                ")
                .ExecuteNonQueryAsync(true, token)
                .ConfigureAwait(false);

            // now we need to remove, from the above, any entries that were enumerated by the
            // UNC-driven backup
            cmdDelete.SetTransaction(m_rtr)
                .SetCommandAndParameters($@"
                        DELETE FROM ""{tempFileSetTable}""
                        WHERE ""FileID"" = @FileId
                    ");

            // enumerate files from new temporary file set, and remove any entries handled by UNC
            cmd.SetCommandAndParameters($@"
                    SELECT
                        ""f"".""Path"",
                        ""fs"".""FileID"",
                        ""fs"".""Lastmodified"",
                        COALESCE(""bs"".""Length"", -1)
                    FROM (
                        SELECT DISTINCT
                            ""FileID"",
                            ""Lastmodified""
                        FROM ""{tempFileSetTable}""
                    ) AS ""fs""
                    LEFT JOIN ""File"" AS ""f""
                        ON ""fs"".""FileID"" = ""f"".""ID""
                    LEFT JOIN ""Blockset"" AS ""bs""
                        ON ""f"".""BlocksetID"" = ""bs"".""ID"";
                ");

            using (new Logging.Timer(LOGTAG, "DeletePreviousFiles", $"Deleting files not included in the current backup"))
                await foreach (var row in cmd.ExecuteReaderEnumerableAsync(token).ConfigureAwait(false))
                {
                    var path = row.ConvertValueToString(0) ?? throw new Exception("Unexpected null value for path");
                    var size = row.ConvertValueToInt64(3);

                    if (exclusionPredicate(path, size))
                        await cmdDelete.SetParameterValue("@FileId", row.ConvertValueToInt64(1))
                            .ExecuteNonQueryAsync(writeLog: false, token) // Not logging because we log the full operation
                            .ConfigureAwait(false);
                }

            // now copy the temporary table into the FileSetEntry table
            await cmd.SetCommandAndParameters($@"
                    INSERT INTO ""FilesetEntry"" (
                        ""FilesetID"",
                        ""FileID"",
                        ""Lastmodified""
                    )
                    SELECT
                        @FilesetId,
                        ""FileID"",
                        ""Lastmodified""
                    FROM ""{tempFileSetTable}""
                ")
                .SetParameterValue("@FilesetId", fileSetId)
                .ExecuteNonQueryAsync(true, token)
                .ConfigureAwait(false);

            await m_rtr.CommitAsync(token).ConfigureAwait(false);
        }

        /// <summary>
        /// Populates the FilesetEntry table with the files from the previous fileset that are not
        /// yet part of the new fileset and that are not covered by the change list. An entry whose
        /// path is listed, is a listed folder, or lies below a listed path marked for recursion,
        /// was examined by the current run and is not copied, so a listed path that no longer
        /// exists drops out of the new fileset.
        /// </summary>
        /// <param name="changes">The change list entries; paths without a trailing separator, and whether everything below the path was rescanned</param>
        /// <param name="sourceRoots">The current source roots; entries outside them are not copied, as a full scan would not find them</param>
        /// <param name="lastFilesetId">The previous fileset, which the change list is relative to</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>The number and combined size of the copied files</returns>
        public async Task<(long Count, long Size)> AppendFilesFromPreviousSetExcludingListAsync(IAsyncEnumerable<(string Path, bool Recurse)> changes, IReadOnlyList<string> sourceRoots, long lastFilesetId, CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand();

            var guid = Library.Utility.Utility.GetHexGuid();
            var candTable = $"AppendFromPrev-Cand-{guid}";
            var listTable = $"AppendFromPrev-List-{guid}";
            var rootTable = $"AppendFromPrev-Roots-{guid}";
            var separator = System.IO.Path.DirectorySeparatorChar.ToString();
            // On a case-insensitive file system paths are compared as the backup compares them;
            // SQLite's NOCASE only folds ASCII, so a renamed "Ärger" would not match "ärger"
            var collation = Library.Utility.Utility.IsFSCaseSensitive ? "" : $" COLLATE {PATH_NOCASE_COLLATION}";
            if (!Library.Utility.Utility.IsFSCaseSensitive)
                m_connection.CreateCollation(PATH_NOCASE_COLLATION, (x, y) => string.Compare(x, y, StringComparison.OrdinalIgnoreCase));

            long count = 0, size = 0;

            try
            {
                // 1. Candidates: the previous fileset's entries that the current run has not
                //    produced, by file id or by path. The full path is materialized so the
                //    comparisons below can use an index
                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        CREATE TEMPORARY TABLE ""{candTable}"" (
                            ""FileID"" INTEGER NOT NULL,
                            ""Path"" TEXT NOT NULL,
                            ""Lastmodified"" INTEGER NOT NULL
                        )
                    ")
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        INSERT INTO ""{candTable}"" (""FileID"", ""Path"", ""Lastmodified"")
                        SELECT
                            ""fe"".""FileID"",
                            ""pp"".""Prefix"" || ""fl"".""Path"",
                            ""fe"".""Lastmodified""
                        FROM ""FilesetEntry"" ""fe""
                        INNER JOIN ""FileLookup"" ""fl"" ON ""fl"".""ID"" = ""fe"".""FileID""
                        INNER JOIN ""PathPrefix"" ""pp"" ON ""pp"".""ID"" = ""fl"".""PrefixID""
                        WHERE ""fe"".""FilesetID"" = @PreviousFilesetId
                            AND NOT EXISTS (
                                SELECT 1
                                FROM ""FilesetEntry"" ""cur""
                                WHERE ""cur"".""FilesetID"" = @CurrentFilesetId
                                    AND ""cur"".""FileID"" = ""fe"".""FileID""
                            )
                            AND NOT EXISTS (
                                SELECT 1
                                FROM ""FilesetEntry"" ""cur""
                                INNER JOIN ""FileLookup"" ""fl2"" ON ""fl2"".""ID"" = ""cur"".""FileID""
                                WHERE ""cur"".""FilesetID"" = @CurrentFilesetId
                                    AND ""fl2"".""PrefixID"" = ""fl"".""PrefixID""
                                    AND ""fl2"".""Path"" = ""fl"".""Path""
                            )
                    ")
                    .SetParameterValue("@PreviousFilesetId", lastFilesetId)
                    .SetParameterValue("@CurrentFilesetId", m_filesetId)
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"CREATE INDEX ""{candTable}-idx"" ON ""{candTable}"" (""Path""{collation})")
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                // 2. The change list. The prefix is the path with a trailing separator, which
                //    is how a folder is stored and what everything below it starts with
                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        CREATE TEMPORARY TABLE ""{listTable}"" (
                            ""Path"" TEXT NOT NULL,
                            ""Prefix"" TEXT NOT NULL,
                            ""PrefixEnd"" TEXT NOT NULL,
                            ""Recurse"" INTEGER NOT NULL
                        )
                    ")
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"INSERT INTO ""{listTable}"" (""Path"", ""Prefix"", ""PrefixEnd"", ""Recurse"") VALUES (@Path, @Prefix, @PrefixEnd, @Recurse)");

                await foreach (var (path, recurse) in changes.WithCancellation(token).ConfigureAwait(false))
                {
                    var prefix = path.EndsWith(separator, StringComparison.Ordinal) ? path : path + separator;
                    // Everything below the folder starts with the prefix, so it sorts between the
                    // prefix and the prefix with its final separator raised by one. The separator
                    // and the character after it are not letters, so case folding keeps the order
                    var prefixEnd = prefix.Substring(0, prefix.Length - 1) + (char)(prefix[prefix.Length - 1] + 1);
                    await cmd.SetParameterValue("@Path", path)
                        .SetParameterValue("@Prefix", prefix)
                        .SetParameterValue("@PrefixEnd", prefixEnd)
                        .SetParameterValue("@Recurse", recurse ? 1 : 0)
                        .ExecuteNonQueryAsync(false, token)
                        .ConfigureAwait(false);
                }

                // 3. Drop what the current run examined: the listed paths themselves, as files
                //    or as folders, and everything below a path marked for recursion
                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        DELETE FROM ""{candTable}""
                        WHERE ""Path""{collation} IN (SELECT ""Path"" FROM ""{listTable}"")
                           OR ""Path""{collation} IN (SELECT ""Prefix"" FROM ""{listTable}"")
                    ")
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        DELETE FROM ""{candTable}""
                        WHERE ""rowid"" IN (
                            SELECT ""c"".""rowid""
                            FROM ""{listTable}"" ""l""
                            INNER JOIN ""{candTable}"" ""c""
                                ON ""c"".""Path"" >= ""l"".""Prefix""{collation}
                                AND ""c"".""Path"" < ""l"".""PrefixEnd""{collation}
                            WHERE ""l"".""Recurse"" = 1
                        )
                    ")
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                // 4. Drop what lies outside the current sources, such as a root that is
                //    missing now, which a full scan would not find either
                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        CREATE TEMPORARY TABLE ""{rootTable}"" (
                            ""Path"" TEXT NOT NULL,
                            ""Prefix"" TEXT NOT NULL,
                            ""PrefixEnd"" TEXT NOT NULL
                        )
                    ")
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"INSERT INTO ""{rootTable}"" (""Path"", ""Prefix"", ""PrefixEnd"") VALUES (@Path, @Prefix, @PrefixEnd)");
                foreach (var root in sourceRoots)
                {
                    var path = root.TrimEnd(System.IO.Path.DirectorySeparatorChar);
                    if (path.Length == 0)
                        path = root;
                    var prefix = path.EndsWith(separator, StringComparison.Ordinal) ? path : path + separator;
                    var prefixEnd = prefix.Substring(0, prefix.Length - 1) + (char)(prefix[prefix.Length - 1] + 1);
                    await cmd.SetParameterValue("@Path", path)
                        .SetParameterValue("@Prefix", prefix)
                        .SetParameterValue("@PrefixEnd", prefixEnd)
                        .ExecuteNonQueryAsync(false, token)
                        .ConfigureAwait(false);
                }

                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        DELETE FROM ""{candTable}""
                        WHERE NOT EXISTS (
                            SELECT 1
                            FROM ""{rootTable}"" ""r""
                            WHERE ""{candTable}"".""Path""{collation} = ""r"".""Path""
                                OR ""{candTable}"".""Path""{collation} = ""r"".""Prefix""
                                OR (""{candTable}"".""Path"" >= ""r"".""Prefix""{collation} AND ""{candTable}"".""Path"" < ""r"".""PrefixEnd""{collation})
                        )
                    ")
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                // 5. Copy the rest, and count the files among them for the statistics
                await cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        INSERT INTO ""FilesetEntry"" (""FilesetID"", ""FileID"", ""Lastmodified"")
                        SELECT @CurrentFilesetId, ""FileID"", ""Lastmodified""
                        FROM ""{candTable}""
                    ")
                    .SetParameterValue("@CurrentFilesetId", m_filesetId)
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                cmd.SetTransaction(m_rtr)
                    .SetCommandAndParameters($@"
                        SELECT COUNT(*), COALESCE(SUM(""bs"".""Length""), 0)
                        FROM ""{candTable}"" ""c""
                        INNER JOIN ""FileLookup"" ""fl"" ON ""fl"".""ID"" = ""c"".""FileID""
                        INNER JOIN ""Blockset"" ""bs"" ON ""bs"".""ID"" = ""fl"".""BlocksetID""
                    ");

                await foreach (var row in cmd.ExecuteReaderEnumerableAsync(token).ConfigureAwait(false))
                {
                    count = row.ConvertValueToInt64(0);
                    size = row.ConvertValueToInt64(1);
                }
            }
            finally
            {
                foreach (var table in new[] { candTable, listTable, rootTable })
                {
                    try
                    {
                        await cmd.SetTransaction(m_rtr)
                            .ExecuteNonQueryAsync($@"DROP TABLE IF EXISTS ""{table}""", default)
                            .ConfigureAwait(false);
                    }
                    catch { /* best-effort cleanup */ }
                }
            }

            await m_rtr.CommitAsync(token).ConfigureAwait(false);
            return (count, size);
        }

        /// <summary>
        /// The collation that compares paths case-insensitively, as the backup does on a case-insensitive file system
        /// </summary>
        private const string PATH_NOCASE_COLLATION = "DUPLICATI_PATH_NOCASE";

        /// <summary>
        /// Checks whether a folder, or anything below it, is part of a fileset
        /// </summary>
        /// <param name="folderPath">The full folder path, ending with a directory separator</param>
        /// <param name="filesetId">The fileset to look in</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>True if the fileset contains the folder or anything below it</returns>
        public async Task<bool> IsFolderOrDescendantInFilesetAsync(string folderPath, long filesetId, CancellationToken token)
        {
            if (filesetId < 0)
                return false;

            if (await IsPathInFilesetAsync(folderPath, filesetId, token).ConfigureAwait(false))
                return true;

            // Everything below the folder has a prefix that starts with the folder path, so it sorts
            // between the folder path and the folder path with its final separator raised by one
            var prefixEnd = folderPath.Substring(0, folderPath.Length - 1) + (char)(folderPath[folderPath.Length - 1] + 1);
            await using var cmd = m_connection.CreateCommand();
            cmd.SetTransaction(m_rtr)
                .SetCommandAndParameters(@"
                    SELECT 1
                    FROM ""PathPrefix"" ""pp""
                    INNER JOIN ""FileLookup"" ""fl"" ON ""fl"".""PrefixID"" = ""pp"".""ID""
                    INNER JOIN ""FilesetEntry"" ""fe"" ON ""fe"".""FileID"" = ""fl"".""ID""
                    WHERE ""pp"".""Prefix"" >= @Prefix
                        AND ""pp"".""Prefix"" < @PrefixEnd
                        AND ""fe"".""FilesetID"" = @FilesetId
                    LIMIT 1
                ")
                .SetParameterValue("@Prefix", folderPath)
                .SetParameterValue("@PrefixEnd", prefixEnd)
                .SetParameterValue("@FilesetId", filesetId);

            await foreach (var _ in cmd.ExecuteReaderEnumerableAsync(token).ConfigureAwait(false))
                return true;

            return false;
        }

        /// <summary>
        /// Checks whether a path is part of a fileset
        /// </summary>
        /// <param name="path">The full path; folders end with a directory separator</param>
        /// <param name="filesetId">The fileset to look in</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>True if the fileset contains the path</returns>
        public async Task<bool> IsPathInFilesetAsync(string path, long filesetId, CancellationToken token)
        {
            if (filesetId < 0)
                return false;

            var split = SplitIntoPrefixAndName(path);
            await using var cmd = m_connection.CreateCommand();
            cmd.SetTransaction(m_rtr)
                .SetCommandAndParameters(@"
                    SELECT 1
                    FROM ""FilesetEntry"" ""fe""
                    INNER JOIN ""FileLookup"" ""fl"" ON ""fl"".""ID"" = ""fe"".""FileID""
                    INNER JOIN ""PathPrefix"" ""pp"" ON ""pp"".""ID"" = ""fl"".""PrefixID""
                    WHERE ""fe"".""FilesetID"" = @FilesetId
                        AND ""pp"".""Prefix"" = @Prefix
                        AND ""fl"".""Path"" = @Name
                    LIMIT 1
                ")
                .SetParameterValue("@FilesetId", filesetId)
                .SetParameterValue("@Prefix", split.Key)
                .SetParameterValue("@Name", split.Value);

            await foreach (var _ in cmd.ExecuteReaderEnumerableAsync(token).ConfigureAwait(false))
                return true;

            return false;
        }

        /// <summary>
        /// Creates a timestamped backup operation to correctly associate the fileset with the time it was created.
        /// </summary>
        /// <param name="volumeid">The ID of the fileset volume to update.</param>
        /// <param name="timestamp">The timestamp of the operation to create.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains the ID of the created fileset.</returns>
        public override async Task<long> CreateFilesetAsync(long volumeid, DateTime timestamp, CancellationToken token)
        {
            return m_filesetId = await base.CreateFilesetAsync(volumeid, timestamp, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Retrieves the names of temporary fileset volumes that are incomplete.
        /// </summary>
        /// <param name="latestOnly">If true, only the latest incomplete fileset volume will be returned.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains a list of volume names.</returns>
        public async Task<IEnumerable<string>> GetTemporaryFilelistVolumeNamesAsync(bool latestOnly, CancellationToken token)
        {
            var incompleteFilesetIDs = GetIncompleteFilesetsAsync(token).OrderBy(x => x.Value).Select(x => x.Key);

            if (!await incompleteFilesetIDs.AnyAsync(token).ConfigureAwait(false))
                return [];

            if (latestOnly)
                incompleteFilesetIDs = new long[] {
                    await incompleteFilesetIDs.LastAsync(token).ConfigureAwait(false)
                }
                    .ToAsyncEnumerable();

            var volumeNames = new List<string>();
            await foreach (var filesetID in incompleteFilesetIDs.ConfigureAwait(false))
                volumeNames.Add((
                    await GetRemoteVolumeFromFilesetIDAsync(filesetID, token)
                        .ConfigureAwait(false)
                ).Name);

            return volumeNames;
        }

        /// <summary>
        /// Retrieves the names of remote volumes that are missing index files.
        /// A volume without a hash was only seen in a listing when the database was recreated.
        /// Its blocks are not known, so an index file cannot be made for it.
        /// </summary>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>An asynchronous enumerable of volume names that are missing index files.</returns>
        public async IAsyncEnumerable<string> GetMissingIndexFilesAsync([EnumeratorCancellation] CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr)
                .SetCommandAndParameters(@"
                    SELECT ""Name""
                    FROM ""RemoteVolume""
                    WHERE
                        ""Type"" = @Type
                        AND NOT ""ID"" IN (
                            SELECT ""BlockVolumeID""
                            FROM ""IndexBlockLink""
                        )
                        AND ""State"" IN (@States)
                        AND ""Hash"" IS NOT NULL
                        AND ""Hash"" != ''
                ")
                .SetParameterValue("@Type", RemoteVolumeType.Blocks.ToString())
                .ExpandInClauseParameterMssqlite("@States", [
                    RemoteVolumeState.Uploaded.ToString(),
                    RemoteVolumeState.Verified.ToString()
                ]);

            await using var rd = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false);
            while (await rd.ReadAsync(token).ConfigureAwait(false))
                yield return rd.ConvertValueToString(0) ?? throw new Exception("Unexpected null value for volume name");
        }

        /// <summary>
        /// Moves a block from one volume to another.
        /// </summary>
        /// <param name="blockkey">The hash of the block to move.</param>
        /// <param name="size">The size of the block to move.</param>
        /// <param name="sourcevolumeid">The ID of the source volume.</param>
        /// <param name="targetvolumeid">The ID of the target volume.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the block is moved.</returns>
        public async Task MoveBlockToVolumeAsync(string blockkey, long size, long sourcevolumeid, long targetvolumeid, CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            var c = await cmd.SetCommandAndParameters(@"
                    UPDATE ""Block""
                    SET ""VolumeID"" = @NewVolumeId
                    WHERE
                        ""Hash"" = @Hash
                        AND ""Size"" = @Size
                        AND ""VolumeID"" = @PreviousVolumeId
                    ")
                .SetParameterValue("@NewVolumeId", targetvolumeid)
                .SetParameterValue("@Hash", blockkey)
                .SetParameterValue("@Size", size)
                .SetParameterValue("@PreviousVolumeId", sourcevolumeid)
                .ExecuteNonQueryAsync(true, token)
                .ConfigureAwait(false);

            if (c != 1)
                throw new Exception($"Failed to move block {blockkey}:{size} from volume {sourcevolumeid}, count: {c}");
        }

        /// <summary>
        /// Safely deletes a remote volume by checking if it has any associated blocks.
        /// If it does, an exception is thrown; otherwise, the volume is removed.
        /// </summary>
        /// <param name="name">The name of the remote volume to delete.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the remote volume is safely deleted.</returns>
        /// <exception cref="Exception">Thrown if the volume has associated blocks.</exception>
        public async Task SafeDeleteRemoteVolumeAsync(string name, CancellationToken token)
        {
            var volumeid = await GetRemoteVolumeIDAsync(name, token).ConfigureAwait(false);

            await using var cmd = m_connection.CreateCommand(m_rtr);
            var c = await cmd.SetCommandAndParameters(@"
                    SELECT COUNT(*)
                    FROM ""Block""
                    WHERE ""VolumeID"" = @VolumeId
                ")
                .SetParameterValue("@VolumeId", volumeid)
                .ExecuteScalarInt64Async(-1, token)
                .ConfigureAwait(false);

            if (c != 0)
                throw new Exception($"Failed to safe-delete volume {name}, blocks: {c}");

            await RemoveRemoteVolumeAsync(name, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Retrieves the hashes of blocks that are on the blocklist for a given volume.
        /// </summary>
        /// <param name="name">The name of the volume to check.</param>
        /// <param name="token"> The cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains an array of blocklist hashes.</returns>
        public async Task<string[]> GetBlocklistHashesAsync(string name, CancellationToken token)
        {
            var volumeid = GetRemoteVolumeIDAsync(name, token);
            await using var cmd = m_connection.CreateCommand(m_rtr);
            // Grab the strings and return as array to avoid concurrent access to the IEnumerable
            cmd.SetCommandAndParameters(@"
                    SELECT DISTINCT ""Block"".""Hash""
                    FROM ""Block""
                    WHERE
                        ""Block"".""VolumeID"" = @VolumeId
                        AND ""Block"".""Hash"" IN (
                            SELECT ""Hash""
                            FROM ""BlocklistHash""
                        )
                ")
                .SetParameterValue("@VolumeId", volumeid);

            return await cmd.ExecuteReaderEnumerableAsync(token)
                .Select(x => x.ConvertValueToString(0) ?? throw new Exception("Unexpected null value for blocklist hash"))
                .ToArrayAsync(cancellationToken: token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Retrieves a path from the database, to tell which kind of system the paths are from.
        /// Any path that is not empty answers that, so the first one found is returned. Picking
        /// the longest one, as this once did, builds and sorts every path in the database.
        /// </summary>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains a path, or null if no paths exist.</returns>
        public async Task<string?> GetFirstPathAsync(CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            var v0 = await cmd.ExecuteScalarAsync(@"
                    SELECT ""Path""
                    FROM ""File""
                    WHERE ""Path"" != ''
                    LIMIT 1
                ", token)
                .ConfigureAwait(false);

            if (v0 == null || v0 == DBNull.Value)
                return null;

            return v0.ToString();
        }

        /// <summary>
        /// Retrieves the change journal data for file set.
        /// </summary>
        /// <param name="fileSetId">The Fileset-ID.</param>
        /// <returns>An asynchronous enumerable of USN journal data entries.</returns>
        public async IAsyncEnumerable<Interface.USNJournalDataEntry> GetChangeJournalDataAsync(long fileSetId, [EnumeratorCancellation] CancellationToken token)
        {
            var data = new List<Interface.USNJournalDataEntry>();

            await using var cmd = m_connection.CreateCommand(@"
                SELECT
                    ""VolumeName"",
                    ""JournalID"",
                    ""NextUSN"",
                    ""ConfigHash""
                FROM ""ChangeJournalData""
                WHERE ""FilesetID"" = @FilesetId
            ")
                .SetTransaction(m_rtr)
                .SetParameterValue("@FilesetId", fileSetId);

            await using var rd = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false);
            while (await rd.ReadAsync(token).ConfigureAwait(false))
            {
                yield return new Interface.USNJournalDataEntry
                {
                    // Both columns are NOT NULL
                    Volume = rd.ConvertValueToString(0) ?? "",
                    JournalId = rd.ConvertValueToInt64(1),
                    NextUsn = rd.ConvertValueToInt64(2),
                    ConfigHash = rd.ConvertValueToString(3) ?? ""
                };
            }
        }

        /// <summary>
        /// Adds NTFS change journal data for file set and volume.
        /// </summary>
        /// <param name="data">Data to add.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the data is added.</returns>
        /// <exception cref="Exception">Thrown if unable to add change journal entry.</exception>
        public async Task CreateChangeJournalDataAsync(IEnumerable<Interface.USNJournalDataEntry> data, CancellationToken token)
        {
            using (new Logging.Timer(LOGTAG, "CreateChangeJournalData", "Inserting USN entries"))
                foreach (var entry in data)
                {
                    await using var cmd = m_connection.CreateCommand(m_rtr);
                    var c = await cmd.SetCommandAndParameters(@"
                        INSERT INTO ""ChangeJournalData"" (
                            ""FilesetID"",
                            ""VolumeName"",
                            ""JournalID"",
                            ""NextUSN"",
                            ""ConfigHash""
                        )
                        VALUES (
                            @FilesetId,
                            @VolumeName,
                            @JournalId,
                            @NextUsn,
                            @ConfigHash
                        );
                    ")
                        .SetParameterValue("@FilesetId", m_filesetId)
                        .SetParameterValue("@VolumeName", entry.Volume)
                        .SetParameterValue("@JournalId", entry.JournalId)
                        .SetParameterValue("@NextUsn", entry.NextUsn)
                        .SetParameterValue("@ConfigHash", entry.ConfigHash)
                        .ExecuteNonQueryAsync(writeLog: false, token) // Not logging, as we log the whole operation
                        .ConfigureAwait(false);

                    if (c != 1)
                        throw new Exception("Unable to add change journal entry");
                }

            await m_rtr.CommitAsync(token: token).ConfigureAwait(false);
        }

        /// <summary>
        /// Moves the position in the NTFS change journal to the fileset before the given one. Used when
        /// a fileset is dropped because nothing needed uploading. The paths the dropped fileset failed on
        /// are stored as source provider state, which is moved the same way, so they are still read again.
        /// </summary>
        /// <param name="fileSetId">The fileset being dropped.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the position is moved.</returns>
        public async Task MoveChangeJournalDataToPreviousFilesetAsync(long fileSetId, CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            var previousFilesetId = await GetPreviousFilesetIDAsync(cmd, OperationTimestamp, fileSetId, token).ConfigureAwait(false);
            if (previousFilesetId < 0)
                return;

            await cmd.SetCommandAndParameters(@"
                UPDATE ""ChangeJournalData""
                SET ""NextUsn"" = ""New"".""NextUsn""
                FROM ""ChangeJournalData"" AS ""New""
                WHERE
                    ""ChangeJournalData"".""FilesetID"" = @PreviousFilesetId
                    AND ""New"".""FilesetID"" = @FilesetId
                    AND ""New"".""VolumeName"" = ""ChangeJournalData"".""VolumeName""
                    AND ""New"".""JournalID"" = ""ChangeJournalData"".""JournalID""
            ")
                .SetParameterValue("@PreviousFilesetId", previousFilesetId)
                .SetParameterValue("@FilesetId", fileSetId)
                .ExecuteNonQueryAsync(true, token)
                .ConfigureAwait(false);

            await m_rtr.CommitAsync(token: token).ConfigureAwait(false);
        }

        /// <summary>
        /// Retrieves the change-tracking state a source provider stored with a fileset.
        /// </summary>
        /// <param name="fileSetId">The fileset ID.</param>
        /// <param name="scope">The provider scope.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>The stored state, or <c>null</c> if the fileset has no state for the scope.</returns>
        public async Task<SourceProviderState?> GetSourceProviderStateAsync(long fileSetId, string scope, CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(@"
                SELECT
                    ""Key"",
                    ""Value"",
                    ""ConfigHash""
                FROM ""SourceProviderState""
                WHERE
                    ""FilesetID"" = @FilesetId
                    AND ""Scope"" = @Scope
            ")
                .SetTransaction(m_rtr)
                .SetParameterValue("@FilesetId", fileSetId)
                .SetParameterValue("@Scope", scope);

            string? configHash = null;
            var rows = new Dictionary<string, string>(StringComparer.Ordinal);
            await using var rd = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false);
            while (await rd.ReadAsync(token).ConfigureAwait(false))
            {
                rows[rd.ConvertValueToString(0) ?? ""] = rd.ConvertValueToString(1) ?? "";
                configHash ??= rd.ConvertValueToString(2) ?? "";
            }

            return configHash == null ? null : new SourceProviderState(configHash, rows);
        }

        /// <summary>
        /// Stores the change-tracking state of a source provider with the current fileset.
        /// </summary>
        /// <param name="scope">The provider scope.</param>
        /// <param name="configHash">The hash of the configuration the state is recorded under.</param>
        /// <param name="rows">The state rows.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the state is stored.</returns>
        public async Task CreateSourceProviderStateAsync(string scope, string configHash, IReadOnlyDictionary<string, string> rows, CancellationToken token)
        {
            using (new Logging.Timer(LOGTAG, "CreateSourceProviderState", "Inserting source provider state"))
                await InsertSourceProviderStateAsync(m_filesetId, scope, configHash, rows, token).ConfigureAwait(false);

            await m_rtr.CommitAsync(token: token).ConfigureAwait(false);
        }

        /// <summary>
        /// Moves the change-tracking state stored with a fileset to the fileset before it. Used when
        /// a fileset is dropped because nothing needed uploading: the two filesets then have the same
        /// content, so the state the enumeration ended with describes the previous fileset as well.
        /// </summary>
        /// <param name="fileSetId">The fileset being dropped.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the state is moved.</returns>
        public async Task MoveSourceProviderStateToPreviousFilesetAsync(long fileSetId, CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            var previousFilesetId = await GetPreviousFilesetIDAsync(cmd, OperationTimestamp, fileSetId, token).ConfigureAwait(false);
            if (previousFilesetId < 0)
                return;

            using (new Logging.Timer(LOGTAG, "MoveSourceProviderState", "Moving source provider state to the previous fileset"))
            {
                // The previous fileset's rows for the scopes that have new state are replaced
                await cmd.SetCommandAndParameters(@"
                    DELETE FROM ""SourceProviderState""
                    WHERE
                        ""FilesetID"" = @PreviousFilesetId
                        AND ""Scope"" IN (
                            SELECT DISTINCT ""Scope""
                            FROM ""SourceProviderState""
                            WHERE ""FilesetID"" = @FilesetId
                        )
                ")
                    .SetParameterValue("@PreviousFilesetId", previousFilesetId)
                    .SetParameterValue("@FilesetId", fileSetId)
                    .ExecuteNonQueryAsync(writeLog: false, token)
                    .ConfigureAwait(false);

                await cmd.SetCommandAndParameters(@"
                    UPDATE ""SourceProviderState""
                    SET ""FilesetID"" = @PreviousFilesetId
                    WHERE ""FilesetID"" = @FilesetId
                ")
                    .SetParameterValue("@PreviousFilesetId", previousFilesetId)
                    .SetParameterValue("@FilesetId", fileSetId)
                    .ExecuteNonQueryAsync(writeLog: false, token)
                    .ConfigureAwait(false);
            }

            await m_rtr.CommitAsync(token: token).ConfigureAwait(false);
        }

        /// <summary>
        /// Sets the label of the fileset before a fileset, unless that one already has another label. Used
        /// when a fileset is dropped because nothing needed uploading: the two filesets then have the same content.
        /// </summary>
        /// <param name="fileSetId">The fileset being dropped.</param>
        /// <param name="label">The label to set.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited is <c>true</c> if the previous fileset has the label.</returns>
        public async Task<bool> SetPreviousFilesetLabelAsync(long fileSetId, string label, CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            var previousFilesetId = await GetPreviousFilesetIDAsync(cmd, OperationTimestamp, fileSetId, token).ConfigureAwait(false);

            return await cmd.SetCommandAndParameters(@"
                UPDATE ""Fileset""
                SET ""Label"" = @Label
                WHERE
                    ""ID"" = @PreviousFilesetId
                    AND (""Label"" IS NULL OR ""Label"" = @Label)
            ")
                .SetParameterValue("@Label", label)
                .SetParameterValue("@PreviousFilesetId", previousFilesetId)
                .ExecuteNonQueryAsync(writeLog: false, token)
                .ConfigureAwait(false) > 0;
        }

        /// <summary>
        /// Removes the change-tracking state stored with all but the newest filesets. Only the
        /// newest fileset's state is ever read, so older rows are dead weight that would otherwise
        /// grow with every retained version.
        /// </summary>
        /// <param name="filesetsToKeep">The number of newest filesets whose state is kept.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>The number of rows removed.</returns>
        public async Task<long> PruneSourceProviderStateAsync(int filesetsToKeep, CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            var removed = await cmd.SetCommandAndParameters(@"
                DELETE FROM ""SourceProviderState""
                WHERE ""FilesetID"" NOT IN (
                    SELECT ""ID""
                    FROM ""Fileset""
                    ORDER BY ""Timestamp"" DESC
                    LIMIT @Keep
                )
            ")
                .SetParameterValue("@Keep", filesetsToKeep)
                .ExecuteNonQueryAsync(true, token)
                .ConfigureAwait(false);

            await m_rtr.CommitAsync(token: token).ConfigureAwait(false);
            return removed;
        }

        /// <summary>
        /// Inserts source provider state rows for a fileset.
        /// </summary>
        /// <param name="fileSetId">The fileset to insert for.</param>
        /// <param name="scope">The provider scope.</param>
        /// <param name="configHash">The hash of the configuration the state is recorded under.</param>
        /// <param name="rows">The state rows.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the rows are inserted.</returns>
        private async Task InsertSourceProviderStateAsync(long fileSetId, string scope, string configHash, IReadOnlyDictionary<string, string> rows, CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            cmd.SetCommandAndParameters(@"
                INSERT INTO ""SourceProviderState"" (
                    ""FilesetID"",
                    ""Scope"",
                    ""Key"",
                    ""Value"",
                    ""ConfigHash""
                )
                VALUES (
                    @FilesetId,
                    @Scope,
                    @Key,
                    @Value,
                    @ConfigHash
                );
            ");

            foreach (var row in rows)
            {
                var c = await cmd
                    .SetParameterValue("@FilesetId", fileSetId)
                    .SetParameterValue("@Scope", scope)
                    .SetParameterValue("@Key", row.Key)
                    .SetParameterValue("@Value", row.Value)
                    .SetParameterValue("@ConfigHash", configHash)
                    .ExecuteNonQueryAsync(writeLog: false, token) // Not logging, as we log the whole operation
                    .ConfigureAwait(false);

                if (c != 1)
                    throw new Exception("Unable to add source provider state entry");
            }
        }

        /// <summary>
        /// Checks if a blocklist hash is known.
        /// </summary>
        /// <param name="hash">The hash to check.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited returns true if the hash is known, false otherwise.</returns>
        public async Task<bool> IsBlocklistHashKnownAsync(string hash, CancellationToken token)
        {
            var res = await m_getfirstfilesetwithblockinblockset
                .SetTransaction(m_rtr)
                .SetParameterValue("@Hash", hash)
                .ExecuteScalarInt64Async(token)
                .ConfigureAwait(false);

            if (res != -1 && res != m_filesetId)
                return true;
            else
                return !m_blocklistHashes.Add(hash);
        }

        /// <summary>
        /// Removes duplicate path entries from the specified fileset, keeping the entry with the highest FileID.
        /// </summary>
        /// <param name="filesetId">The ID of the fileset to clean up.</param>
        /// <param name="token">The cancellation token to cancel the operation.</param>
        /// <returns>A task that completes when the cleanup is finished.</returns>
        public async Task RemoveDuplicatePathsFromFilesetAsync(long filesetId, CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);

            // Find and delete duplicate paths, keeping the one with the highest FileID
            // Note: FilesetEntry doesn't have an ID column, so we use rowid (or the composite key)
            var sql = @"
                DELETE FROM ""FilesetEntry""
                WHERE (""FilesetID"", ""FileID"") IN (
                    SELECT ""FilesetID"", ""FileID"" FROM (
                        SELECT
                            fe.""FilesetID"",
                            fe.""FileID"",
                            ROW_NUMBER() OVER (
                                PARTITION BY f.""Path""
                                ORDER BY fe.""FileID"" DESC
                            ) as rn
                        FROM ""FilesetEntry"" fe
                        JOIN ""File"" f ON fe.""FileID"" = f.""ID""
                        WHERE fe.""FilesetID"" = @FilesetId
                    ) WHERE rn > 1
                )
            ";

            var deletedCount = await cmd
                .SetCommandAndParameters(sql)
                .SetParameterValue("@FilesetId", filesetId)
                .ExecuteNonQueryAsync(true, token)
                .ConfigureAwait(false);

            if (deletedCount > 0)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "RemovedDuplicatePaths", null,
                    "Removed {0} duplicate path entries from fileset {1}", deletedCount, filesetId);
            }
        }
    }
}
