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
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Microsoft.Data.Sqlite;

namespace Duplicati.Library.Main.Database.Local
{
    /// <summary>
    /// A local database for deleting filesets and blocks.
    /// </summary>
    internal class LocalDeleteDatabase : LocalDatabase
    {
        /// <summary>
        /// The tag used for logging.
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<LocalDeleteDatabase>();

        /// <summary>
        /// Flag for toggling temporary tables; set to empty string if debugging.
        /// </summary>
        private const string TEMPORARY = "TEMPORARY";

        /// <summary>
        /// SQL command to register a duplicate block.
        /// </summary>
        private const string REGISTER_COMMAND = @"
            INSERT OR IGNORE INTO ""DuplicateBlock"" (
                ""BlockID"",
                ""VolumeID""
            )
            SELECT
                ""ID"",
                @VolumeId
            FROM ""Block""
            WHERE
                ""Hash"" = @Hash
                AND ""Size"" = @Size
        ";

        /// <summary>
        /// The command to register a duplicate block.
        /// </summary>
        private SqliteCommand m_registerDuplicateBlockCommand = null!;

        /// <summary>
        /// Creates a new instance of the <see cref="LocalDeleteDatabase"/> class.
        /// </summary>
        /// <param name="path">The path to the database file.</param>
        /// <param name="operation">The operation name.</param>
        /// <param name="dbnew">An optional existing database instance to use. Used to mimic constructor chaining.</param>
        /// <param name="token"> A cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains a new instance of <see cref="LocalDeleteDatabase"/>.</returns>
        public static async Task<LocalDeleteDatabase> CreateAsync(string path, string operation, LocalDeleteDatabase? dbnew, CancellationToken token)
        {
            dbnew ??= new LocalDeleteDatabase();

            dbnew = (LocalDeleteDatabase)
                await CreateLocalDatabaseAsync(path, operation, true, dbnew, token)
                    .ConfigureAwait(false);

            try
            {
                dbnew.m_registerDuplicateBlockCommand =
                    await dbnew.Connection.CreateCommandAsync(REGISTER_COMMAND, token)
                        .ConfigureAwait(false);
            }
            catch
            {
                // The connection is open, but the caller never gets the database that would close
                // it, for instance when an abort cancels the setup
                await ReleaseAfterFailedSetupAsync(dbnew, dbnew.Connection).ConfigureAwait(false);
                throw;
            }

            return dbnew;
        }

        /// <summary>
        /// Creates a new instance of the <see cref="LocalDeleteDatabase"/> class with a parent database.
        /// </summary>
        /// <param name="dbparent">The parent database to use.</param>
        /// <param name="dbnew">An optional existing database instance to use. Used to mimic constructor chaining.</param>
        /// <param name="token"> A cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains a new instance of <see cref="LocalDeleteDatabase"/>.</returns>
        public static async Task<LocalDeleteDatabase> CreateAsync(LocalDatabase dbparent, LocalDeleteDatabase? dbnew, CancellationToken token)
        {
            dbnew ??= new LocalDeleteDatabase();

            dbnew = (LocalDeleteDatabase)
                await CreateLocalDatabaseAsync(dbparent, dbnew, token)
                    .ConfigureAwait(false);

            dbnew.m_registerDuplicateBlockCommand =
                await dbnew.Connection.CreateCommandAsync(REGISTER_COMMAND, token)
                    .ConfigureAwait(false);

            return dbnew;
        }

        /// <summary>
        /// Drops all entries related to operations listed in the table.
        /// </summary>
        /// <param name="toDelete">The fileset entries to delete.</param>
        /// <param name="token"> A cancellation token to cancel the operation.</param>
        /// <returns>An async enumerable of key-value pairs, where the key is the fileset name and the value is the size of the fileset.</returns>
        public async IAsyncEnumerable<KeyValuePair<string, long>> DropFilesetsFromTableAsync(DateTime[] toDelete, [EnumeratorCancellation] CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            var deleted = 0;

            // Resolve the IDs of the filesets being deleted up front, so the
            // cascading deletes can target exactly those rows instead of scanning
            // the full tables for entries that are no longer referenced.
            // Their dlist volume IDs are read at the same time: one may already be
            // marked for deletion, and it is still counted against the filesets below.
            var filesetIds = new List<long>(toDelete.Length);
            var volumeIds = new List<long>(toDelete.Length);
            await using (var tempTable = await TemporaryDbValueList.CreateAsync(this, toDelete.Select(Library.Utility.Utility.NormalizeDateTimeToEpochSeconds), token).ConfigureAwait(false))
            {
                var timestamps = await tempTable.GetInClauseAsync(token).ConfigureAwait(false);
                cmd.SetCommandAndParameters($@"
                        SELECT
                            ""ID"",
                            ""VolumeID""
                        FROM ""Fileset""
                        WHERE ""Timestamp"" IN ({timestamps})
                    ");

                await using var idReader = await cmd.ExecuteReaderAsync(true, token).ConfigureAwait(false);
                while (await idReader.ReadAsync(token).ConfigureAwait(false))
                {
                    filesetIds.Add(idReader.ConvertValueToInt64(0));
                    volumeIds.Add(idReader.ConvertValueToInt64(1));
                }
            }

            if (filesetIds.Count != toDelete.Length)
                throw new Exception($"Unexpected number of filesets found {filesetIds.Count} vs {toDelete.Length}");

            // Delete the entries one fileset at a time, using an equality match on
            // the leading primary key column. This lets SQLite delete the rows in a
            // single pass over the index. A multi-value "IN (SELECT ...)" predicate
            // forces a two-pass delete where every matching key is first collected
            // in an ephemeral table; with temp_store=MEMORY that table lives in RAM
            // and grows with the number of FilesetEntry rows being removed, which
            // can be hundreds of millions of rows for large backups with many
            // versions and exhaust the available memory.
            await using (var filesetEntryCmd = m_connection.CreateCommand(m_rtr).SetCommandAndParameters(@"
                    DELETE FROM ""FilesetEntry""
                    WHERE ""FilesetID"" = @FilesetId
                "))
            await using (var changeJournalCmd = m_connection.CreateCommand(m_rtr).SetCommandAndParameters(@"
                    DELETE FROM ""ChangeJournalData""
                    WHERE ""FilesetID"" = @FilesetId
                "))
            await using (var sourceProviderStateCmd = m_connection.CreateCommand(m_rtr).SetCommandAndParameters(@"
                    DELETE FROM ""SourceProviderState""
                    WHERE ""FilesetID"" = @FilesetId
                "))
            await using (var filesetCmd = m_connection.CreateCommand(m_rtr).SetCommandAndParameters(@"
                    DELETE FROM ""Fileset""
                    WHERE ""ID"" = @FilesetId
                "))
            {
                foreach (var filesetId in filesetIds)
                {
                    await filesetEntryCmd.SetParameterValue("@FilesetId", filesetId)
                        .ExecuteNonQueryAsync(true, token)
                        .ConfigureAwait(false);

                    await changeJournalCmd.SetParameterValue("@FilesetId", filesetId)
                        .ExecuteNonQueryAsync(true, token)
                        .ConfigureAwait(false);

                    await sourceProviderStateCmd.SetParameterValue("@FilesetId", filesetId)
                        .ExecuteNonQueryAsync(true, token)
                        .ConfigureAwait(false);

                    deleted += await filesetCmd.SetParameterValue("@FilesetId", filesetId)
                        .ExecuteNonQueryAsync(true, token)
                        .ConfigureAwait(false);
                }

                if (deleted != toDelete.Length)
                    throw new Exception($"Unexpected number of deleted filesets {deleted} vs {toDelete.Length}");
            }

            //Then we delete anything that is no longer being referenced
            await cmd.ExecuteNonQueryAsync(@"
                    DELETE FROM ""FileLookup""
                    WHERE ""ID"" NOT IN (
                        SELECT ""FileID""
                        FROM ""FilesetEntry""
                    )
                ", token)
                .ConfigureAwait(false);

            await cmd.ExecuteNonQueryAsync(@"
                    DELETE FROM ""Metadataset""
                    WHERE ""ID"" NOT IN (
                        SELECT ""MetadataID""
                        FROM ""FileLookup""
                    )
                ", token)
                .ConfigureAwait(false);

            await cmd.ExecuteNonQueryAsync(@"
                    DELETE FROM ""Blockset""
                    WHERE ""ID"" NOT IN (
                        SELECT ""BlocksetID""
                        FROM ""FileLookup""
                        UNION
                            SELECT ""BlocksetID""
                            FROM ""Metadataset""
                    )
                ", token)
                .ConfigureAwait(false);

            await cmd.ExecuteNonQueryAsync(@"
                    DELETE FROM ""BlocksetEntry""
                    WHERE ""BlocksetID"" NOT IN (
                        SELECT ""ID""
                        FROM ""Blockset""
                    )
                ", token)
                .ConfigureAwait(false);

            await cmd.ExecuteNonQueryAsync(@"
                    DELETE FROM ""BlocklistHash""
                    WHERE ""BlocksetID"" NOT IN (
                        SELECT ""ID""
                        FROM ""Blockset""
                    )
                ", token)
                .ConfigureAwait(false);

            //We save the block info for the remote files, before we delete it
            await cmd.ExecuteNonQueryAsync(@"
                    INSERT INTO ""DeletedBlock"" (
                        ""Hash"",
                        ""Size"",
                        ""VolumeID""
                    )
                    SELECT
                        ""Hash"",
                        ""Size"",
                        ""VolumeID""
                    FROM ""Block""
                    WHERE ""ID"" NOT IN (
                        SELECT ""BlockID"" AS ""BlockID""
                        FROM ""BlocksetEntry""
                        UNION
                            SELECT ""ID""
                            FROM
                                ""Block"",
                                ""BlocklistHash""
                            WHERE ""Block"".""Hash"" = ""BlocklistHash"".""Hash""
                    )
                ", token)
                .ConfigureAwait(false);

            await cmd.ExecuteNonQueryAsync(@"
                    DELETE FROM ""Block""
                    WHERE ""ID"" NOT IN (
                        SELECT ""BlockID""
                        FROM ""BlocksetEntry""
                        UNION
                            SELECT ""ID""
                            FROM
                                ""Block"",
                                ""BlocklistHash""
                            WHERE ""Block"".""Hash"" = ""BlocklistHash"".""Hash""
                    )
                ", token)
                .ConfigureAwait(false);

            //Find all remote filesets that are no longer required, and mark them as deleting.
            // A volume that is already being deleted counts only if it belonged to one of the
            // deleted filesets. A dlist volume that is being deleted and has no fileset is
            // already scheduled for removal, whoever left it (a retried upload renames the
            // failed name into one, and so does a delete interrupted before the remote delete),
            // so it is not counted, but it is still returned with the volumes to remove.
            int updated;
            await using (var volumeTable = await TemporaryDbValueList.CreateAsync(this, volumeIds, token).ConfigureAwait(false))
            {
                var deletedVolumes = await volumeTable.GetInClauseAsync(token).ConfigureAwait(false);
                updated = await cmd.SetCommandAndParameters($@"
                        UPDATE ""RemoteVolume""
                        SET ""State"" = @NewState
                        WHERE
                            ""Type"" = @CurrentType
                            AND (
                                ""State"" IN (@AllowedStates)
                                OR (
                                    ""State"" = @NewState
                                    AND ""ID"" IN ({deletedVolumes})
                                )
                            )
                            AND ""ID"" NOT IN (
                                SELECT ""VolumeID""
                                FROM ""Fileset""
                            )
                    ")
                    .SetParameterValue("@NewState", RemoteVolumeState.Deleting.ToString())
                    .SetParameterValue("@CurrentType", RemoteVolumeType.Files.ToString())
                    .ExpandInClauseParameterMssqlite("@AllowedStates", [
                        RemoteVolumeState.Uploaded.ToString(),
                            RemoteVolumeState.Verified.ToString(),
                            RemoteVolumeState.Temporary.ToString()
                    ])
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);
            }

            if (deleted != updated)
                throw new Exception($"Unexpected number of remote volumes marked as deleted. Found {deleted} filesets, but {updated} volumes");

            cmd.SetCommandAndParameters(@"
                    SELECT
                        ""Name"",
                        ""Size""
                    FROM ""RemoteVolume""
                    WHERE
                        ""Type"" = @Type
                        AND ""State"" = @State
                ")
                .SetParameterValue("@Type", RemoteVolumeType.Files.ToString())
                .SetParameterValue("@State", RemoteVolumeState.Deleting.ToString());

            await using var rd = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false);
            while (await rd.ReadAsync(token).ConfigureAwait(false))
                yield return new KeyValuePair<string, long>(
                    rd.ConvertValueToString(0) ?? "",
                    rd.ConvertValueToInt64(1)
                );
        }

        /// <summary>
        /// Returns a collection of IListResultFilesets, where the Version is the backup version number
        /// exposed to the user. This is in contrast to other cases where the Version is the ID in the
        /// Fileset table.
        /// </summary>
        /// <param name="token"> A cancellation token to cancel the operation.</param>
        /// <returns>An async enumerable of IListResultFileset.</returns>
        internal async IAsyncEnumerable<IListResultFileset> FilesetsWithBackupVersionAsync([EnumeratorCancellation] CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            // TODO check if this is still the case? (shouldn't be with new sqlite driver):
            // We can also use the ROW_NUMBER() window function to generate the backup versions,
            // but this requires at least SQLite 3.25, which is not available in some common
            // distributions (e.g., Debian) currently.
            cmd.SetCommandAndParameters(@"
                    SELECT
                        ""IsFullBackup"",
                        ""Timestamp"",
                        ""Label""
                    FROM ""Fileset""
                    ORDER BY ""Timestamp"" DESC
                ");

            await using var reader = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false);
            int version = 0;
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                yield return new ListResultFileset(
                    version++,
                    reader.GetInt32(0),
                    ParseFromEpochSeconds(reader.ConvertValueToInt64(1)).ToLocalTime(),
                    -1L,
                    -1L,
                    reader.ConvertValueToString(2)
                );
            }
        }

        /// <summary>
        /// Resolves the internal Fileset table ID for a given local fileset timestamp.
        /// </summary>
        internal async Task<long> GetFilesetIdByTimeAsync(DateTime filesetTimeLocal, CancellationToken token)
        {
            var filesetTimestamp = Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(filesetTimeLocal);
            await using var cmd = m_connection.CreateCommand(m_rtr);
            return await cmd
                .SetCommandAndParameters(@"SELECT ""ID"" FROM ""Fileset"" WHERE ""Timestamp"" = @Timestamp")
                .SetParameterValue("@Timestamp", filesetTimestamp)
                .ExecuteScalarInt64Async(-1, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Checks whether any non-fileset volumes (block or index) referenced by the given fileset have an active lock.
        /// The lock expiration is stored as epoch seconds in the database.
        /// </summary>
        internal async Task<bool> HasAnyLockedFilesAsync(long filesetId, DateTime nowUtc, CancellationToken token)
        {
            await foreach (var (_, lockUntil) in GetRemoteVolumesDependingOnFilesetsAsync([filesetId], token).ConfigureAwait(false))
                if (lockUntil.HasValue && lockUntil.Value.ToUniversalTime() > nowUtc)
                    return true;

            return false;
        }

        /// <summary>
        /// Represents the usage of a volume in the database.
        /// </summary>
        private struct VolumeUsage
        {
            /// <summary>
            /// The name of the volume.
            /// </summary>
            public readonly string Name;
            /// <summary>
            /// The size of the data stored in the volume.
            /// </summary>
            public readonly long DataSize;
            /// <summary>
            /// The size of the data that is no longer needed in the volume.
            /// </summary>
            public readonly long WastedSize;
            /// <summary>
            /// The size of the data that is compressed in the volume.
            /// </summary>
            public readonly long CompressedSize;

            /// <summary>
            /// Initializes a new instance of the <see cref="VolumeUsage"/> struct.
            /// </summary>
            /// <param name="name">The name of the volume.</param>
            /// <param name="datasize">The size of the data stored in the volume.</param>
            /// <param name="wastedsize">The size of the data that is no longer needed in the volume.</param>
            /// <param name="compressedsize">The size of the data that is compressed in the volume.</param>
            public VolumeUsage(string name, long datasize, long wastedsize, long compressedsize)
            {
                Name = name;
                DataSize = datasize;
                WastedSize = wastedsize;
                CompressedSize = compressedsize;
            }
        }

        /// <summary>
        /// Returns the number of bytes stored in each volume,
        /// and the number of bytes no longer needed in each volume.
        /// The sizes are the uncompressed values.
        /// </summary>
        /// <param name="token"> A cancellation token to cancel the operation.</param>
        /// <returns>
        /// An asynchronous enumerable of <see cref="VolumeUsage"/>, holding the name of the volume,
        /// the size of the data stored in the volume, the size of the data that is no longer needed in the volume,
        /// and the size of the data that is compressed in the volume.
        /// </returns>
        private async IAsyncEnumerable<VolumeUsage> GetWastedSpaceReportAsync([EnumeratorCancellation] CancellationToken token)
        {
            var tmptablename = $"UsageReport-{Library.Utility.Utility.GetHexGuid()}";
            var blocksettimetablename = $"BlocksetTime-{Library.Utility.Utility.GetHexGuid()}";

            var usedBlocks = @"
                SELECT
                    SUM(""Block"".""Size"") AS ""ActiveSize"",
                    ""Block"".""VolumeID"" AS ""VolumeID"" FROM ""Block"",
                    ""Remotevolume""
                WHERE
                    ""Block"".""VolumeID"" = ""Remotevolume"".""ID""
                    AND ""Block"".""ID"" NOT IN (
                        SELECT ""Block"".""ID""
                        FROM
                            ""Block"",
                            ""DeletedBlock""
                        WHERE
                            ""Block"".""Hash"" = ""DeletedBlock"".""Hash""
                            AND ""Block"".""Size"" = ""DeletedBlock"".""Size""
                            AND ""Block"".""VolumeID"" = ""DeletedBlock"".""VolumeID""
                    )
                    GROUP BY ""Block"".""VolumeID""
            ";

            // The scantime of a volume is the timestamp of the oldest fileset that references
            // one of its blocks. Joining the filesets straight through to the blocks expands
            // every block of a file once per fileset the file is in, so the time is first
            // resolved per blockset into a temporary table, and the blocks are then only
            // expanded once. Each step walks an index in the order it groups by, so SQLite
            // never has to sort the rows first, and the memory used is bounded by the number
            // of blocksets, not by the number of block references or filesets.
            var createblocksettime = @$"
                CREATE {TEMPORARY} TABLE ""{blocksettimetablename}"" (
                    ""BlocksetID"" INTEGER PRIMARY KEY,
                    ""Sorttime"" INTEGER
                )
            ";

            var filetime = @"
                SELECT MIN(""Fileset"".""Timestamp"")
                FROM ""FilesetEntry""
                CROSS JOIN ""Fileset""
                WHERE
                    ""FilesetEntry"".""FileID"" = ""FileLookup"".""ID""
                    AND ""Fileset"".""ID"" = ""FilesetEntry"".""FilesetID""
            ";

            // A file that is in no fileset yields NULL, which MIN ignores; a blockset only
            // referenced by such files keeps a NULL scantime and is treated as unreferenced.
            var blocksettimeFromFiles = @$"
                INSERT INTO ""{blocksettimetablename}"" (""BlocksetID"", ""Sorttime"")
                SELECT
                    ""FileLookup"".""BlocksetID"",
                    MIN(({filetime}))
                FROM ""FileLookup""
                WHERE ""FileLookup"".""BlocksetID"" >= 0
                GROUP BY ""FileLookup"".""BlocksetID""
            ";

            var blocksettimeFromMetadata = @$"
                INSERT INTO ""{blocksettimetablename}"" (""BlocksetID"", ""Sorttime"")
                SELECT
                    ""Metadataset"".""BlocksetID"",
                    MIN(({filetime}))
                FROM ""Metadataset""
                CROSS JOIN ""FileLookup""
                WHERE ""FileLookup"".""MetadataID"" = ""Metadataset"".""ID""
                GROUP BY ""Metadataset"".""BlocksetID""
                ON CONFLICT (""BlocksetID"") DO UPDATE SET
                    ""Sorttime"" = COALESCE(MIN(""Sorttime"", ""excluded"".""Sorttime""), ""Sorttime"", ""excluded"".""Sorttime"")
            ";

            var scantime = @$"
                SELECT
                    ""Block"".""VolumeID"" AS ""VolumeID"",
                    MIN(""BlocksetTime"".""Sorttime"") AS ""Sorttime""
                FROM ""Block""
                CROSS JOIN ""BlocksetEntry""
                CROSS JOIN ""{blocksettimetablename}"" ""BlocksetTime""
                WHERE
                    ""BlocksetEntry"".""BlockID"" = ""Block"".""ID""
                    AND ""BlocksetTime"".""BlocksetID"" = ""BlocksetEntry"".""BlocksetID""
                GROUP BY ""Block"".""VolumeID""
            ";

            var active = @$"
                SELECT
                    ""A"".""ActiveSize"" AS ""ActiveSize"",
                    0 AS ""InactiveSize"",
                    ""A"".""VolumeID"" AS ""VolumeID"",
                    CASE
                        WHEN ""B"".""Sorttime"" IS NULL
                        THEN 0
                        ELSE ""B"".""Sorttime""
                    END AS ""Sorttime""
                FROM ({usedBlocks}) ""A""
                LEFT OUTER JOIN ({scantime}) ""B""
                    ON ""B"".""VolumeID"" = ""A"".""VolumeID""
            ";

            var inactive = @"
                SELECT
                    0 AS ""ActiveSize"",
                    SUM(""Size"") AS ""InactiveSize"",
                    ""VolumeID"" AS ""VolumeID"",
                    0 AS ""SortScantime""
                FROM ""DeletedBlock""
                GROUP BY ""VolumeID""
            ";

            var empty = @"
                SELECT
                    0 AS ""ActiveSize"",
                    0 AS ""InactiveSize"",
                    ""Remotevolume"".""ID"" AS ""VolumeID"",
                    0 AS ""SortScantime""
                FROM ""Remotevolume""
                WHERE
                    ""Remotevolume"".""Type"" = @Type
                    AND ""Remotevolume"".""State"" IN (@AllowedStates)
                    AND ""Remotevolume"".""ID"" NOT IN (
                        SELECT ""VolumeID""
                        FROM ""Block""
                    )
            ";

            var combined = $"{active}  UNION {inactive} UNION {empty}";
            var collected = @$"
                SELECT
                    ""VolumeID"" AS ""VolumeID"",
                    SUM(""ActiveSize"") AS ""ActiveSize"",
                    SUM(""InactiveSize"") AS ""InactiveSize"",
                    MAX(""Sorttime"") AS ""Sorttime""
                FROM ({combined})
                GROUP BY ""VolumeID""
            ";

            var createtable = $"{@$"CREATE {TEMPORARY} TABLE ""{tmptablename}"" AS "}{collected}";

            await using var cmd = m_connection.CreateCommand(m_rtr);
            try
            {
                await cmd.ExecuteNonQueryAsync(createblocksettime, token).ConfigureAwait(false);
                await cmd.ExecuteNonQueryAsync(blocksettimeFromFiles, token).ConfigureAwait(false);
                await cmd.ExecuteNonQueryAsync(blocksettimeFromMetadata, token).ConfigureAwait(false);

                await cmd
                    .SetCommandAndParameters(createtable)
                    .SetParameterValue("@Type", RemoteVolumeType.Blocks.ToString())
                    .ExpandInClauseParameterMssqlite("@AllowedStates", [
                        RemoteVolumeState.Uploaded.ToString(),
                            RemoteVolumeState.Verified.ToString()
                    ])
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                cmd.SetCommandAndParameters($@"
                        SELECT
                            ""A"".""Name"",
                            ""B"".""ActiveSize"",
                            ""B"".""InactiveSize"",
                            ""A"".""Size""
                        FROM
                            ""Remotevolume"" ""A"",
                            ""{tmptablename}"" ""B""
                        WHERE ""A"".""ID"" = ""B"".""VolumeID""
                        ORDER BY ""B"".""Sorttime"" ASC
                    ");

                await using var rd = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false);
                while (await rd.ReadAsync(token).ConfigureAwait(false))
                    yield return new VolumeUsage(
                        rd.ConvertValueToString(0) ?? "",
                        rd.ConvertValueToInt64(1, 0) + rd.ConvertValueToInt64(2, 0),
                        rd.ConvertValueToInt64(2, 0),
                        rd.ConvertValueToInt64(3, 0)
                    );
            }
            finally
            {
                try
                {
                    await cmd
                        .ExecuteNonQueryAsync($@"DROP TABLE IF EXISTS ""{tmptablename}"" ", token)
                        .ConfigureAwait(false);
                }
                catch { }
                try
                {
                    await cmd
                        .ExecuteNonQueryAsync($@"DROP TABLE IF EXISTS ""{blocksettimetablename}"" ", token)
                        .ConfigureAwait(false);
                }
                catch { }
            }
        }

        /// <summary>
        /// The space the data of the kept versions takes at the destination, split by the newest
        /// kept version that uses it, so the space left after deleting the oldest versions can be read off.
        /// </summary>
        /// <param name="DataByNewestUse">The compressed size of the block data, by the time of the newest kept version that uses it.</param>
        /// <param name="FilelistSizes">The size of the filelist of each kept version, by its time.</param>
        /// <param name="BlockVolumesSize">The size of all block volumes.</param>
        /// <param name="IndexVolumesSize">The size of all index volumes.</param>
        internal sealed record KeptSizeEstimate(
            IReadOnlyDictionary<DateTime, long> DataByNewestUse,
            IReadOnlyDictionary<DateTime, long> FilelistSizes,
            long BlockVolumesSize,
            long IndexVolumesSize);

        /// <summary>
        /// Estimates the space the data of the given versions takes at the destination. A block
        /// counts with its share of the compressed size of its volume, so data that is no longer
        /// used, and is waiting for a compact, is not counted.
        /// </summary>
        /// <param name="filesetsToKeep">The times of the versions to keep.</param>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>The estimate, with times in UTC.</returns>
        internal async Task<KeptSizeEstimate> EstimateKeptSizeAsync(IEnumerable<DateTime> filesetsToKeep, CancellationToken token)
        {
            var keeptable = $"Keep-{Library.Utility.Utility.GetHexGuid()}";
            var blocksettable = $"BlocksetNewestUse-{Library.Utility.Utility.GetHexGuid()}";
            var blocktable = $"BlockNewestUse-{Library.Utility.Utility.GetHexGuid()}";

            await using var cmd = m_connection.CreateCommand(m_rtr);
            try
            {
                await cmd.ExecuteNonQueryAsync($@"
                    CREATE {TEMPORARY} TABLE ""{keeptable}"" (
                        ""ID"" INTEGER PRIMARY KEY,
                        ""Timestamp"" INTEGER NOT NULL
                    )
                ", token).ConfigureAwait(false);

                await cmd
                    .SetCommandAndParameters($@"
                        INSERT INTO ""{keeptable}"" (""ID"", ""Timestamp"")
                        SELECT ""ID"", ""Timestamp""
                        FROM ""Fileset""
                        WHERE ""Timestamp"" IN (@Timestamps)
                    ")
                    .ExpandInClauseParameterMssqlite("@Timestamps", filesetsToKeep.Select(x => (object)Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(x)).ToArray())
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                // The newest kept version that uses each blockset, for the contents and the metadata of files
                await cmd.ExecuteNonQueryAsync($@"
                    CREATE {TEMPORARY} TABLE ""{blocksettable}"" (
                        ""BlocksetID"" INTEGER PRIMARY KEY,
                        ""NewestUse"" INTEGER NOT NULL
                    )
                ", token).ConfigureAwait(false);

                await cmd.ExecuteNonQueryAsync($@"
                    INSERT INTO ""{blocksettable}"" (""BlocksetID"", ""NewestUse"")
                    SELECT
                        ""FileLookup"".""BlocksetID"",
                        MAX(""Keep"".""Timestamp"")
                    FROM ""{keeptable}"" ""Keep""
                    CROSS JOIN ""FilesetEntry""
                    CROSS JOIN ""FileLookup""
                    WHERE
                        ""FilesetEntry"".""FilesetID"" = ""Keep"".""ID""
                        AND ""FileLookup"".""ID"" = ""FilesetEntry"".""FileID""
                        AND ""FileLookup"".""BlocksetID"" >= 0
                    GROUP BY ""FileLookup"".""BlocksetID""
                ", token).ConfigureAwait(false);

                await cmd.ExecuteNonQueryAsync($@"
                    INSERT INTO ""{blocksettable}"" (""BlocksetID"", ""NewestUse"")
                    SELECT
                        ""Metadataset"".""BlocksetID"",
                        MAX(""Keep"".""Timestamp"")
                    FROM ""{keeptable}"" ""Keep""
                    CROSS JOIN ""FilesetEntry""
                    CROSS JOIN ""FileLookup""
                    CROSS JOIN ""Metadataset""
                    WHERE
                        ""FilesetEntry"".""FilesetID"" = ""Keep"".""ID""
                        AND ""FileLookup"".""ID"" = ""FilesetEntry"".""FileID""
                        AND ""Metadataset"".""ID"" = ""FileLookup"".""MetadataID""
                    GROUP BY ""Metadataset"".""BlocksetID""
                    ON CONFLICT (""BlocksetID"") DO UPDATE SET
                        ""NewestUse"" = MAX(""NewestUse"", ""excluded"".""NewestUse"")
                ", token).ConfigureAwait(false);

                // The newest kept version that uses each block, through the blocksets and their blocklists
                await cmd.ExecuteNonQueryAsync($@"
                    CREATE {TEMPORARY} TABLE ""{blocktable}"" (
                        ""BlockID"" INTEGER PRIMARY KEY,
                        ""NewestUse"" INTEGER NOT NULL
                    )
                ", token).ConfigureAwait(false);

                await cmd.ExecuteNonQueryAsync($@"
                    INSERT INTO ""{blocktable}"" (""BlockID"", ""NewestUse"")
                    SELECT
                        ""BlocksetEntry"".""BlockID"",
                        MAX(""Blockset"".""NewestUse"")
                    FROM ""{blocksettable}"" ""Blockset""
                    CROSS JOIN ""BlocksetEntry""
                    WHERE ""BlocksetEntry"".""BlocksetID"" = ""Blockset"".""BlocksetID""
                    GROUP BY ""BlocksetEntry"".""BlockID""
                ", token).ConfigureAwait(false);

                await cmd.ExecuteNonQueryAsync($@"
                    INSERT INTO ""{blocktable}"" (""BlockID"", ""NewestUse"")
                    SELECT
                        ""Block"".""ID"",
                        MAX(""Blockset"".""NewestUse"")
                    FROM ""{blocksettable}"" ""Blockset""
                    CROSS JOIN ""BlocklistHash""
                    CROSS JOIN ""Block""
                    WHERE
                        ""BlocklistHash"".""BlocksetID"" = ""Blockset"".""BlocksetID""
                        AND ""Block"".""Hash"" = ""BlocklistHash"".""Hash""
                    GROUP BY ""Block"".""ID""
                    ON CONFLICT (""BlockID"") DO UPDATE SET
                        ""NewestUse"" = MAX(""NewestUse"", ""excluded"".""NewestUse"")
                ", token).ConfigureAwait(false);

                // Each block counts with its share of the compressed size of its volume
                var dataByNewestUse = new Dictionary<DateTime, long>();
                cmd.SetCommandAndParameters($@"
                    SELECT
                        ""Used"".""NewestUse"",
                        SUM(CAST(""Block"".""Size"" AS REAL) * ""Volume"".""Ratio"")
                    FROM ""{blocktable}"" ""Used""
                    CROSS JOIN ""Block""
                    CROSS JOIN (
                        SELECT
                            ""Remotevolume"".""ID"" AS ""VolumeID"",
                            CAST(""Remotevolume"".""Size"" AS REAL) / (
                                COALESCE((SELECT SUM(""Size"") FROM ""Block"" WHERE ""VolumeID"" = ""Remotevolume"".""ID""), 0)
                                + COALESCE((SELECT SUM(""Size"") FROM ""DeletedBlock"" WHERE ""VolumeID"" = ""Remotevolume"".""ID""), 0)
                            ) AS ""Ratio""
                        FROM ""Remotevolume""
                        WHERE
                            ""Remotevolume"".""Type"" = @Type
                            AND ""Remotevolume"".""State"" IN (@States)
                            AND ""Remotevolume"".""Size"" > 0
                    ) ""Volume""
                    WHERE
                        ""Block"".""ID"" = ""Used"".""BlockID""
                        AND ""Volume"".""VolumeID"" = ""Block"".""VolumeID""
                    GROUP BY ""Used"".""NewestUse""
                ")
                    .SetParameterValue("@Type", RemoteVolumeType.Blocks.ToString())
                    .ExpandInClauseParameterMssqlite("@States", [RemoteVolumeState.Uploaded.ToString(), RemoteVolumeState.Verified.ToString()]);

                await using (var rd = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false))
                    while (await rd.ReadAsync(token).ConfigureAwait(false))
                        dataByNewestUse[ParseFromEpochSeconds(rd.ConvertValueToInt64(0))] = (long)Math.Round(rd.IsDBNull(1) ? 0 : rd.GetDouble(1));

                var filelistSizes = new Dictionary<DateTime, long>();
                cmd.SetCommandAndParameters($@"
                    SELECT
                        ""Keep"".""Timestamp"",
                        COALESCE(""Remotevolume"".""Size"", 0)
                    FROM ""{keeptable}"" ""Keep""
                    CROSS JOIN ""Fileset""
                    CROSS JOIN ""Remotevolume""
                    WHERE
                        ""Fileset"".""ID"" = ""Keep"".""ID""
                        AND ""Remotevolume"".""ID"" = ""Fileset"".""VolumeID""
                ");
                await using (var rd = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false))
                    while (await rd.ReadAsync(token).ConfigureAwait(false))
                        filelistSizes[ParseFromEpochSeconds(rd.ConvertValueToInt64(0))] = Math.Max(0, rd.ConvertValueToInt64(1));

                async Task<long> VolumesSizeAsync(RemoteVolumeType type)
                    => await cmd
                        .SetCommandAndParameters(@"
                            SELECT COALESCE(SUM(""Size""), 0)
                            FROM ""Remotevolume""
                            WHERE
                                ""Type"" = @Type
                                AND ""State"" IN (@States)
                                AND ""Size"" > 0
                        ")
                        .SetParameterValue("@Type", type.ToString())
                        .ExpandInClauseParameterMssqlite("@States", [RemoteVolumeState.Uploaded.ToString(), RemoteVolumeState.Verified.ToString()])
                        .ExecuteScalarInt64Async(0, token)
                        .ConfigureAwait(false);

                return new KeptSizeEstimate(
                    dataByNewestUse,
                    filelistSizes,
                    await VolumesSizeAsync(RemoteVolumeType.Blocks).ConfigureAwait(false),
                    await VolumesSizeAsync(RemoteVolumeType.Index).ConfigureAwait(false));
            }
            finally
            {
                foreach (var table in new[] { blocktable, blocksettable, keeptable })
                {
                    try
                    {
                        await cmd.ExecuteNonQueryAsync($@"DROP TABLE IF EXISTS ""{table}"" ", token).ConfigureAwait(false);
                    }
                    catch { }
                }
            }
        }

        /// <summary>
        /// Generates a report on the volumes that can be reclaimed or compacted.
        /// </summary>
        public interface ICompactReport
        {
            /// <summary>
            /// Gets the volumes that can be deleted.
            /// </summary>
            IEnumerable<string> DeleteableVolumes { get; }
            /// <summary>
            /// Gets the volumes that can be compacted.
            /// </summary>
            IEnumerable<string> CompactableVolumes { get; }
            /// <summary>
            /// Gets the report on whether reclamation or compaction should be performed.
            /// </summary>
            bool ShouldReclaim { get; }
            /// <summary>
            /// Gets the report on whether compaction should be performed.
            /// </summary>
            bool ShouldCompact { get; }
            /// <summary>
            /// Emits the report data to the log.
            /// </summary>
            void ReportCompactData();
        }

        /// <summary>
        /// A report on the volumes that can be reclaimed or compacted.
        /// </summary>
        private class CompactReport : ICompactReport
        {
            /// <summary>
            /// The report to emit to the log.
            /// </summary>
            private readonly IEnumerable<VolumeUsage> m_report;
            /// <summary>
            /// The volumes that can be fully deleted.
            /// </summary>
            private readonly IEnumerable<VolumeUsage> m_cleandelete;
            /// <summary>
            /// The volumes that have wasted space.
            /// </summary>
            private readonly IEnumerable<VolumeUsage> m_wastevolumes;
            /// <summary>
            /// The volumes that are smaller than the specified size.
            /// </summary>
            private readonly IEnumerable<VolumeUsage> m_smallvolumes;

            /// <summary>
            /// The count of volumes that can be fully deleted.
            /// </summary>
            private readonly long m_deletablevolumes;
            /// <summary>
            /// The total size of wasted space across all volumes.
            /// </summary>
            private readonly long m_wastedspace;
            /// <summary>
            /// The total size of small volumes.
            /// </summary>
            private readonly long m_smallspace;
            /// <summary>
            /// The total size of all data across all volumes.
            /// </summary>
            private readonly long m_fullsize;
            /// <summary>
            /// The count of small volumes.
            /// </summary>
            private readonly long m_smallvolumecount;

            /// <summary>
            /// The threshold for wasted space percentage to trigger compaction.
            /// </summary>
            private readonly long m_wastethreshold;
            /// <summary>
            /// The size of the volume to trigger compaction.
            /// </summary>
            private readonly long m_volsize;
            /// <summary>
            /// The maximum number of small files to trigger compaction.
            /// </summary>
            private readonly long m_maxsmallfilecount;
            /// <summary>
            /// The volumes compacted to bring the block volumes within <see cref="m_sizetarget"/>.
            /// </summary>
            private readonly IEnumerable<VolumeUsage> m_sizevolumes;
            /// <summary>
            /// The largest size the block volumes should take, or 0 for no limit.
            /// </summary>
            private readonly long m_sizetarget;
            /// <summary>
            /// The size of all block volumes.
            /// </summary>
            private readonly long m_storedsize;

            /// <summary>
            /// Initializes a new instance of the <see cref="CompactReport"/> class.
            /// </summary>
            /// <param name="volsize">The size of the volume to trigger compaction.</param>
            /// <param name="wastethreshold">The threshold for wasted space percentage to trigger compaction.</param>
            /// <param name="smallfilesize">The size of small files to trigger compaction.</param>
            /// <param name="maxsmallfilecount">The maximum number of small files to trigger compaction.</param>
            /// <param name="report">The report data containing volume usage information.</param>
            /// <param name="sizetarget">The largest size the block volumes should take, or 0 for no limit.</param>
            public CompactReport(long volsize, long wastethreshold, long smallfilesize, long maxsmallfilecount, IEnumerable<VolumeUsage> report, long sizetarget = 0)
            {
                m_report = report;

                m_cleandelete = (from n in m_report where n.DataSize <= n.WastedSize select n).ToArray();
                m_wastevolumes = from n in m_report where ((((n.WastedSize / (float)n.DataSize) * 100) >= wastethreshold) || (((n.WastedSize / (float)volsize) * 100) >= wastethreshold)) && !m_cleandelete.Contains(n) select n;
                m_smallvolumes = from n in m_report where n.CompressedSize <= smallfilesize && !m_cleandelete.Contains(n) select n;

                m_wastethreshold = wastethreshold;
                m_volsize = volsize;
                m_maxsmallfilecount = maxsmallfilecount;

                m_deletablevolumes = m_cleandelete.Count();
                m_fullsize = report.Select(x => x.DataSize).Sum();

                m_wastedspace = m_wastevolumes.Select(x => x.WastedSize).Sum();
                m_smallspace = m_smallvolumes.Select(x => x.CompressedSize).Sum();
                m_smallvolumecount = m_smallvolumes.Count();

                m_sizetarget = sizetarget;
                m_storedsize = m_report.Select(x => x.CompressedSize).Sum();
                var names = SelectVolumesToFitSize(
                    m_report.Except(m_cleandelete).Select(x => (x.Name, x.DataSize, x.WastedSize, x.CompressedSize)),
                    m_storedsize - m_cleandelete.Select(x => x.CompressedSize).Sum(),
                    sizetarget).ToHashSet();
                m_sizevolumes = m_report.Where(x => names.Contains(x.Name)).ToArray();
            }

            /// <summary>
            /// Emits the report data to the log.
            /// </summary>
            public void ReportCompactData()
            {
                var wastepercentage = ((m_wastedspace / (float)m_fullsize) * 100);
                Logging.Log.WriteVerboseMessage(LOGTAG, "FullyDeletableCount", "Found {0} fully deletable volume(s)", m_deletablevolumes);
                Logging.Log.WriteVerboseMessage(LOGTAG, "SmallVolumeCount", "Found {0} small volumes(s) with a total size of {1}", m_smallvolumes.Count(), Library.Utility.Utility.FormatSizeString(m_smallspace));
                Logging.Log.WriteVerboseMessage(LOGTAG, "WastedSpaceVolumes", "Found {0} volume(s) with a total of {1:F2}% wasted space ({2} of {3})", m_wastevolumes.Count(), wastepercentage, Library.Utility.Utility.FormatSizeString(m_wastedspace), Library.Utility.Utility.FormatSizeString(m_fullsize));

                if (m_deletablevolumes > 0)
                    Logging.Log.WriteInformationMessage(LOGTAG, "CompactReason", "Compacting because there are {0} fully deletable volume(s)", m_deletablevolumes);
                else if (wastepercentage >= m_wastethreshold && m_wastevolumes.Count() >= 2)
                    Logging.Log.WriteInformationMessage(LOGTAG, "CompactReason", "Compacting because there is {0:F2}% wasted space and the limit is {1}%", wastepercentage, m_wastethreshold);
                else if (m_smallspace > m_volsize)
                    Logging.Log.WriteInformationMessage(LOGTAG, "CompactReason", "Compacting because there are {0} in small volumes and the volume size is {1}", Library.Utility.Utility.FormatSizeString(m_smallspace), Library.Utility.Utility.FormatSizeString(m_volsize));
                else if (m_smallvolumecount > m_maxsmallfilecount)
                    Logging.Log.WriteInformationMessage(LOGTAG, "CompactReason", "Compacting because there are {0} small volumes and the maximum is {1}", m_smallvolumecount, m_maxsmallfilecount);
                else if (m_sizevolumes.Any())
                    Logging.Log.WriteInformationMessage(LOGTAG, "CompactReason", "Compacting {0} volume(s) because the block volumes take {1}, more than the {2} that fits within --{3}", m_sizevolumes.Count(), Library.Utility.Utility.FormatSizeString(m_storedsize), Library.Utility.Utility.FormatSizeString(m_sizetarget), "keep-size");
                else
                    Logging.Log.WriteInformationMessage(LOGTAG, "CompactReason", "Compacting not required");
            }

            /// <summary>
            /// Gets a value indicating whether reclamation should be performed.
            /// </summary>
            public bool ShouldReclaim
            {
                get
                {
                    return m_deletablevolumes > 0;
                }
            }

            /// <summary>
            /// Gets a value indicating whether compaction should be performed.
            /// </summary>
            public bool ShouldCompact
            {
                get
                {
                    return (((m_wastedspace / (float)m_fullsize) * 100) >= m_wastethreshold && m_wastevolumes.Count() >= 2) || m_smallspace > m_volsize || m_smallvolumecount > m_maxsmallfilecount || m_sizevolumes.Any();
                }
            }

            /// <summary>
            /// Gets the volumes that can be deleted.
            /// </summary>
            public IEnumerable<string> DeleteableVolumes
            {
                get { return from n in m_cleandelete select n.Name; }
            }

            /// <summary>
            /// Gets the volumes that can be compacted.
            /// </summary>
            public IEnumerable<string> CompactableVolumes
            {
                get
                {
                    //The order matters, we compact old volumes together first,
                    // as we anticipate old data will stay around, where never data
                    // is more likely to be discarded again
                    return m_wastevolumes.Union(m_smallvolumes).Union(m_sizevolumes).Select(x => x.Name).Distinct();
                }
            }
        }

        /// <summary>
        /// Gets a compact report on the volumes that can be reclaimed or compacted.
        /// </summary>
        /// <param name="volsize">The size of the volume to trigger compaction.</param>
        /// <param name="wastethreshold">The threshold for wasted space percentage to trigger compaction.</param>
        /// <param name="smallfilesize">The size of small files to trigger compaction.</param>
        /// <param name="maxsmallfilecount">The maximum number of small files to trigger compaction.</param>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains an instance of <see cref="ICompactReport"/>.</returns>
        /// <param name="sizetarget">The largest size the block volumes should take, or 0 for no limit. Volumes with unused data are compacted until they fit.</param>
        public async Task<ICompactReport> GetCompactReportAsync(long volsize, long wastethreshold, long smallfilesize, long maxsmallfilecount, CancellationToken token, long sizetarget = 0)
        {
            return new CompactReport(
                volsize,
                wastethreshold,
                smallfilesize,
                maxsmallfilecount,
                await GetWastedSpaceReportAsync(token)
                    .ToListAsync(cancellationToken: token)
                    .ConfigureAwait(false),
                sizetarget
            );
        }

        /// <summary>
        /// Picks the volumes to compact so the block volumes fit within a size, those that free the most first.
        /// Compacting a volume frees the share of its size that holds unused data.
        /// </summary>
        /// <param name="volumes">The volumes that are not fully unused.</param>
        /// <param name="storedSize">The size the block volumes take once the fully unused ones are deleted.</param>
        /// <param name="sizeTarget">The largest size the block volumes should take, or 0 for no limit.</param>
        /// <returns>The names of the volumes to compact.</returns>
        internal static IEnumerable<string> SelectVolumesToFitSize(IEnumerable<(string Name, long DataSize, long WastedSize, long CompressedSize)> volumes, long storedSize, long sizeTarget)
        {
            if (sizeTarget <= 0 || storedSize <= sizeTarget)
                yield break;

            var excess = storedSize - sizeTarget;
            var candidates = volumes
                .Where(x => x.WastedSize > 0 && x.DataSize > 0)
                .Select(x => (x.Name, Freed: (long)(x.CompressedSize * Math.Min(1.0, x.WastedSize / (double)x.DataSize))))
                .OrderByDescending(x => x.Freed);

            foreach (var (name, freed) in candidates)
            {
                if (excess <= 0)
                    yield break;
                excess -= freed;
                yield return name;
            }
        }

        /// <summary>
        /// Registers a block as duplicated to a new volume.
        /// This is used when a block is moved to a new volume, and we want to keep track of it.
        /// </summary>
        public interface IBlockQuery : IDisposable
        {
            /// <summary>
            /// Checks if a block is in use. If volumeId is not -1, check specific volume.
            /// </summary>
            /// <param name="hash">The hash of the block.</param>
            /// <param name="size">The size of the block.</param>
            /// <param name="volumeId">The volume ID to check, or -1 to check all volumes.</param>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>A task that when awaited returns true if the block is in use, false otherwise.</returns>
            Task<bool> UseBlockAsync(string hash, long size, long volumeId, CancellationToken token);
        }

        /// <summary>
        /// A helper class to query blocks in the database.
        /// </summary>
        private class BlockQuery : IBlockQuery
        {
            /// <summary>
            /// The database instance to use for the queries.
            /// </summary>
            private LocalDatabase m_db = null!;

            /// <summary>
            /// The command used to query blocks in the database.
            /// </summary>
            private SqliteCommand m_command = null!;

            [Obsolete("Calling this constructor will throw an exception. Use CreateAsync() instead.")]
            public BlockQuery(SqliteConnection connection, SqliteTransaction? transaction)
            {
                throw new NotImplementedException("Use CreateAsync() instead");
            }

            /// <summary>
            /// Constructs a new instance of the <see cref="BlockQuery"/> class.
            /// It is private to prevent instantiation without CreateAsync.
            /// </summary>
            private BlockQuery() { }

            /// <summary>
            /// Creates a new instance of the <see cref="BlockQuery"/> class.
            /// </summary>
            /// <param name="db">The local database to use for the queries.</param>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>A task that when awaited returns a new instance of <see cref="BlockQuery"/>.</returns>
            public static async Task<BlockQuery> CreateAsync(LocalDatabase db, CancellationToken token)
            {
                return new BlockQuery
                {
                    m_db = db,
                    m_command = await db.Connection.CreateCommandAsync(@"
                        SELECT ""VolumeID""
                        FROM ""Block""
                        WHERE
                            ""Hash"" = @Hash
                            AND ""Size"" = @Size
                    ", token)
                        .ConfigureAwait(false)
                };
            }

            /// <inheritdoc />
            public async Task<bool> UseBlockAsync(string hash, long size, long volumeId, CancellationToken token)
            {
                var r = await m_command
                    .SetTransaction(m_db.Transaction)
                    .SetParameterValue("@Hash", hash)
                    .SetParameterValue("@Size", size)
                    .ExecuteScalarInt64Async(-1, token)
                    .ConfigureAwait(false);

                if (r == -1)
                {
                    return false;
                }
                else if (volumeId == -1)
                {
                    return true;
                }
                else
                {
                    // Check that the volume id matches
                    return r == volumeId;
                }
            }

            public void Dispose()
            {
                if (m_command != null)
                    try { m_command.Dispose(); }
                    finally { m_command = null!; }
            }
        }

        /// <summary>
        /// Builds a lookup table to enable faster response to block queries.
        /// </summary>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        public async Task<IBlockQuery> CreateBlockQueryHelperAsync(CancellationToken token)
        {
            return await BlockQuery.CreateAsync(this, token).ConfigureAwait(false);
        }

        /// <summary>
        /// Registers a block as moved to a new volume.
        /// </summary>
        /// <param name="hash">The hash of the block.</param>
        /// <param name="size">The size of the block.</param>
        /// <param name="volumeID">The new volume ID.</param>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>A task that when completed indicates the block has been registered.</returns>
        public async Task RegisterDuplicatedBlockAsync(string hash, long size, long volumeID, CancellationToken token)
        {
            // Using INSERT OR IGNORE to avoid duplicate entries, result may be 1 or 0
            await m_registerDuplicateBlockCommand
                .SetTransaction(m_rtr)
                .SetParameterValue("@VolumeId", volumeID)
                .SetParameterValue("@Hash", hash)
                .SetParameterValue("@Size", size)
                .ExecuteNonQueryAsync(true, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// After new volumes are uploaded, this method will update the blocks from the old volumes to point to the new volumes.
        /// </summary>
        /// <param name="filename">The file to remove.</param>
        /// <param name="volumeIdsToBeRemoved">The volume IDs that will be removed.</param>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>A task that when completed indicates the operation has finished.</returns>
        public async Task PrepareForDeleteAsync(string filename, IEnumerable<long> volumeIdsToBeRemoved, CancellationToken token)
        {
            var deletedVolume = await GetRemoteVolumeAsync(filename, token)
                .ConfigureAwait(false);
            if (deletedVolume.Type != RemoteVolumeType.Blocks)
                return;

            await using var cmd = m_connection.CreateCommand(m_rtr);
            var updatedBlocks = $"BlocksToUpdate-{Library.Utility.Utility.GetHexGuid()}";
            var replacementBlocks = $"ReplacementBlocks-{Library.Utility.Utility.GetHexGuid()}";
            try
            {
                await cmd.SetCommandAndParameters($@"
                        CREATE {TEMPORARY} TABLE ""{updatedBlocks}"" AS
                        SELECT ""ID""
                        FROM ""Block""
                        WHERE ""VolumeID"" = @VolumeId
                    ")
                    .SetParameterValue("@VolumeId", deletedVolume.ID)
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                await using (var tempTable = await TemporaryDbValueList.CreateAsync(this, volumeIdsToBeRemoved, token).ConfigureAwait(false))
                    await (
                        await cmd.SetCommandAndParameters($@"
                                CREATE {TEMPORARY} TABLE ""{replacementBlocks}"" AS
                                SELECT
                                    ""BlockID"",
                                    MAX(""VolumeID"") AS ""VolumeID""
                                FROM ""DuplicateBlock""
                                WHERE
                                    ""VolumeID"" NOT IN (@VolumeIds)
                                    AND ""BlockID"" IN (
                                        SELECT ""ID""
                                        FROM ""{updatedBlocks}""
                                    )
                                    GROUP BY ""BlockID""
                            ")
                        .ExpandInClauseParameterMssqliteAsync("@VolumeIds", tempTable, token)
                        .ConfigureAwait(false)
                    )
                        .ExecuteNonQueryAsync(true, token)
                        .ConfigureAwait(false);

                // The update below looks up the replacement of each block of the volume,
                // which read the whole table for each block without an index
                await cmd.ExecuteNonQueryAsync($@"
                        CREATE UNIQUE INDEX ""{replacementBlocks}-BlockID""
                        ON ""{replacementBlocks}"" (""BlockID"")
                    ", token)
                    .ConfigureAwait(false);

                var targetCount = await cmd.ExecuteScalarInt64Async($@"
                        SELECT COUNT(*)
                        FROM ""{updatedBlocks}""
                    ", token)
                    .ConfigureAwait(false);

                if (targetCount == 0)
                    return;

                var replacementCount = await cmd.ExecuteScalarInt64Async($@"
                        SELECT COUNT(*)
                        FROM ""{replacementBlocks}""
                    ", token)
                    .ConfigureAwait(false);

                var updateCount = await cmd.SetCommandAndParameters(@$"
                        UPDATE ""Block""
                        SET ""VolumeID"" = (
                            SELECT ""VolumeID""
                            FROM ""{replacementBlocks}""
                            WHERE
                                ""{replacementBlocks}"".""BlockID"" = ""Block"".""ID""
                                AND ""Block"".""VolumeID"" = @VolumeId
                        )
                        WHERE ""Block"".""VolumeID"" = @VolumeId
                        AND ""Block"".""ID"" IN (SELECT ""BlockID"" FROM ""{replacementBlocks}"")
                    ")
                    .SetParameterValue("@VolumeId", deletedVolume.ID)
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);

                var deleteCount = await cmd.ExecuteNonQueryAsync(@$"
                        DELETE FROM ""DuplicateBlock""
                        WHERE
                            (
                                ""DuplicateBlock"".""BlockID"",
                                ""DuplicateBlock"".""VolumeID""
                            ) IN (
                                SELECT
                                    ""RB"".""BlockID"",
                                    ""RB"".""VolumeID""
                                FROM ""{replacementBlocks}"" ""RB""
                            )
                    ", token)
                    .ConfigureAwait(false);

                if (targetCount != updateCount
                    || replacementCount != deleteCount
                    || updateCount != deleteCount)
                {
                    throw new Exception($"Unexpected number of rows updated. Expected {targetCount} but got updated {updateCount}, deleted {deleteCount}, and replaced {replacementCount}");
                }

                // Remove knowledge of any old blocks
                await cmd.SetCommandAndParameters(@$"
                        DELETE FROM ""DuplicateBlock""
                        WHERE ""VolumeID"" = @VolumeId
                    ")
                    .SetParameterValue("@VolumeId", deletedVolume.ID)
                    .ExecuteNonQueryAsync(true, token)
                    .ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await cmd.ExecuteNonQueryAsync($@"DROP TABLE IF EXISTS ""{updatedBlocks}"" ", token)
                        .ConfigureAwait(false);
                }
                catch { }
                try
                {
                    await cmd.ExecuteNonQueryAsync($@"DROP TABLE IF EXISTS ""{replacementBlocks}"" ", token)
                        .ConfigureAwait(false);
                }
                catch { }
            }
        }

        /// <summary>
        /// Calculates the sequence in which files should be deleted based on their relations.
        /// </summary>
        /// <param name="deleteableVolumes">Block volumes slated for deletion.</param>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>An asynchronous enumerable of <see cref="IRemoteVolume"/> that represents the order in which volumes should be deleted.</returns>
        public async IAsyncEnumerable<IRemoteVolume> ReOrderDeleteableVolumesAsync(IEnumerable<IRemoteVolume> deleteableVolumes, [EnumeratorCancellation] CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand(m_rtr);
            // Although the generated index volumes are always in pairs,
            // this code handles many-to-many relations between
            // index files and block volumes, should this be added later
            var lookupBlock = new Dictionary<string, List<IRemoteVolume>>();
            var lookupIndexfiles = new Dictionary<string, List<string>>();

            cmd.SetCommandAndParameters(@"
                    SELECT
                        ""C"".""Name"",
                        ""B"".""Name"",
                        ""B"".""Hash"",
                        ""B"".""Size""
                    FROM
                        ""IndexBlockLink"" A,
                        ""RemoteVolume"" B,
                        ""RemoteVolume"" C
                    WHERE
                        ""A"".""IndexVolumeID"" = ""B"".""ID""
                        AND ""A"".""BlockVolumeID"" = ""C"".""ID""
                        AND ""B"".""Hash"" IS NOT NULL
                        AND ""B"".""Size"" IS NOT NULL
                ");

            await using (var rd = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false))
                while (await rd.ReadAsync(token).ConfigureAwait(false))
                {
                    var name = rd.ConvertValueToString(0) ?? "";
                    if (!lookupBlock.TryGetValue(name, out var indexfileList))
                    {
                        indexfileList = new List<IRemoteVolume>();
                        lookupBlock.Add(name, indexfileList);
                    }

                    var v = new RemoteVolume(
                        rd.ConvertValueToString(1),
                        rd.ConvertValueToString(2),
                        rd.ConvertValueToInt64(3)
                    );
                    indexfileList.Add(v);

                    if (!lookupIndexfiles.TryGetValue(v.Name, out var blockList))
                    {
                        blockList = new List<string>();
                        lookupIndexfiles.Add(v.Name, blockList);
                    }
                    blockList.Add(name);
                }

            foreach (var r in deleteableVolumes.Distinct())
            {
                // Return the input
                yield return r;
                if (lookupBlock.TryGetValue(r.Name, out var indexfileList))
                    foreach (var sh in indexfileList)
                    {
                        if (lookupIndexfiles.TryGetValue(sh.Name, out var backref))
                        {
                            //If this is the last reference,
                            // remove the index file as well
                            if (backref.Remove(r.Name) && backref.Count == 0)
                                yield return sh;
                        }
                    }
            }
        }

    }
}
