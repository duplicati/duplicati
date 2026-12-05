using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Library.Interface;
using Duplicati.Library.ResultSerialization;
using System.Runtime.CompilerServices;


#nullable enable

namespace Duplicati.Library.Main.Database.Sync;

/// <summary>
/// Local database for the sync operation.
/// </summary>
/// <remarks>
/// The sync database holds three distinct kinds of state, kept separate by purpose:
/// <list type="bullet">
/// <item><c>RemoteInventory</c> - the observed-remote cache: a snapshot of what a
/// <see cref="IBackendManager.ListAsync"/> call returned. It is the diff baseline
/// against the local source and is refreshed by listing. It is NOT written to as
/// part of recording operation intent.</item>
/// <item><c>PendingOperation</c> - the intent journal: rows are inserted BEFORE an
/// upload/update/delete is attempted and removed once it completes or is reconciled.
/// Leftover rows on resume make a crash recoverable: they say exactly what was being
/// attempted, so the program can reconcile against a fresh listing instead of
/// silently dropping state.</item>
/// <item><c>RemoteOperation</c> - an append-only audit log of completed backend calls,
/// purged by time. Distinct from <c>PendingOperation</c>: this records what happened,
/// <c>PendingOperation</c> records what is about to happen.</item>
/// <item><c>LogData</c> - the result of each run, shown in the job log. Purged by the
/// log-retention option, like the log of a backup database.</item>
/// </list>
/// </remarks>
public class LocalSyncDatabase : IDisposable, IBackendManagerDatabase
{
    private readonly SqliteConnection m_connection;

    /// <summary>
    /// The threshold for automatic purging of the <c>RemoteOperation</c> audit log.
    /// </summary>
    private static readonly TimeSpan AuditLogPurgeAge = TimeSpan.FromDays(30);

    /// <summary>
    /// The minimum interval between automatic purges of the <c>RemoteOperation</c>
    /// audit log. Purging on every logged operation would be a full-table scan per
    /// call; throttling to a coarse interval keeps that cost amortized. The
    /// <c>RemoteOperationTimestamp</c> index makes the purge itself cheap when it
    /// does run.
    /// </summary>
    private static readonly TimeSpan AuditLogPurgeInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// The UTC time the audit-log purge last ran, used to throttle purges to at most
    /// once per <see cref="AuditLogPurgeInterval"/>. Defaulted to <c>DateTime.MinValue</c>
    /// so the first log call does not immediately trigger a purge.
    /// </summary>
    private DateTime m_lastAuditPurgeUtc = DateTime.MinValue;

    public LocalSyncDatabase(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir!);

        m_connection = SQLiteLoader.LoadConnection(path);
        try
        {
            DatabaseUpgrader.UpgradeDatabase(m_connection, path, typeof(DatabaseSchemaMarker));
        }
        catch
        {
            m_connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Runs the supplied action inside a single explicit SQLite transaction, so the
    /// writes it contains commit atomically. Used to make an operation's "mark
    /// complete" writes (inventory update + pending-operation removal) all-or-nothing,
    /// preventing a crash from leaving the inventory and intent journal mutually
    /// inconsistent.
    /// </summary>
    /// <param name="action">The writes to perform inside the transaction.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the transaction has been committed.</returns>
    public async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        if (action == null) throw new ArgumentNullException(nameof(action));

        await using var tx = await m_connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await action(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Removes every row from the <c>PendingOperation</c> intent journal.
    /// </summary>
    /// <remarks>
    /// This should only be called once leftover in-flight operations have been
    /// reconciled against a fresh remote listing. Clearing without reconciling
    /// discards the recoverability that the intent journal exists to provide.
    /// </remarks>
    public async Task ClearPendingOperationsAsync(CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"DELETE FROM ""PendingOperation"";";
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken);
    }

    /// <summary>
    /// Inserts or updates a row in the <c>RemoteInventory</c> observed-state cache.
    /// </summary>
    public async Task UpsertInventoryAsync(string relativePath, long size, DateTime lastModified, string? contentHash, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO ""RemoteInventory"" (""RelativePath"", ""Size"", ""LastModified"", ""ContentHash"", ""LastVerified"")
            VALUES (@path, @size, @modified, @hash, @verified)
            ON CONFLICT(""RelativePath"") DO UPDATE SET
                ""Size""=excluded.""Size"",
                ""LastModified""=excluded.""LastModified"",
                ""ContentHash""=excluded.""ContentHash"",
                ""LastVerified""=excluded.""LastVerified"";
        ";
        cmd.Parameters.AddWithValue("@path", relativePath);
        cmd.Parameters.AddWithValue("@size", size);
        cmd.Parameters.AddWithValue("@modified", lastModified.ToUniversalTime().ToString("O"));
        cmd.Parameters.AddWithValue("@hash", (object?)contentHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@verified", DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken);
    }

    /// <summary>
    /// Records an in-flight operation in the <c>PendingOperation</c> intent journal,
    /// or updates the <c>Attempts</c> counter of an existing row for the same path.
    /// </summary>
    /// <param name="path">The relative path the operation targets on the remote destination.</param>
    /// <param name="operation">The intended operation.</param>
    /// <param name="size">The expected size of the file, if known, for verification on resume.</param>
    /// <param name="hash">The expected hash of the file, if known, for verification on resume.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    public async Task UpsertPendingOperationAsync(string path, SyncOperation operation, long? size, string? hash, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO ""PendingOperation"" (""Path"", ""Operation"", ""Size"", ""Hash"", ""StartedAt"", ""Attempts"")
            VALUES (@path, @operation, @size, @hash, @startedAt, 0)
            ON CONFLICT(""Path"") DO UPDATE SET
                ""Operation""=excluded.""Operation"",
                ""Size""=excluded.""Size"",
                ""Hash""=excluded.""Hash"",
                ""StartedAt""=excluded.""StartedAt"",
                ""Attempts""=""PendingOperation"".""Attempts"" + 1;
        ";
        cmd.Parameters.AddWithValue("@path", path);
        cmd.Parameters.AddWithValue("@operation", operation.ToString());
        cmd.Parameters.AddWithValue("@size", (object?)size ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@hash", (object?)hash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@startedAt", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(DateTime.UtcNow));
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken);
    }

    /// <summary>
    /// Removes a row from the <c>RemoteInventory</c> observed-state cache.
    /// </summary>
    public async Task RemoveInventoryAsync(string relativePath, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"DELETE FROM ""RemoteInventory"" WHERE ""RelativePath"" = @path;";
        cmd.Parameters.AddWithValue("@path", relativePath);
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken);
    }

    /// <summary>
    /// Removes a row from the <c>PendingOperation</c> intent journal, indicating
    /// that the in-flight operation has completed or been reconciled.
    /// </summary>
    public async Task RemovePendingOperationAsync(string path, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"DELETE FROM ""PendingOperation"" WHERE ""Path"" = @path;";
        cmd.Parameters.AddWithValue("@path", path);
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken);
    }

    /// <summary>
    /// Gets a single inventory item by relative path, or null if no such row exists.
    /// </summary>
    public async Task<InventoryItem?> GetInventoryItemAsync(string relativePath, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"SELECT ""RelativePath"", ""Size"", ""LastModified"", ""ContentHash"" FROM ""RemoteInventory"" WHERE ""RelativePath"" = @path;";
        cmd.Parameters.AddWithValue("@path", relativePath);
        await using var reader = await cmd.ExecuteReaderAsync(writeLog: false, cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            return new InventoryItem
            {
                RelativePath = reader.GetString(0),
                Size = reader.GetInt64(1),
                LastModified = DateTime.Parse(reader.GetString(2)).ToUniversalTime(),
                ContentHash = await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetString(3)
            };
        }

        return null;
    }

    /// <summary>
    /// Enumerates the inventory items that are direct children of the given folder.
    /// </summary>
    /// <remarks>
    /// The folder is addressed by its relative path using '/' as the separator,
    /// matching the convention used throughout the sync handler. An empty (or null)
    /// <paramref name="folder"/> denotes the backend root and yields the top-level
    /// entries (relative paths containing no '/'). A non-empty folder yields entries
    /// whose relative path starts with <c>"{folder}/"</c> and contain no further '/'.
    /// Sub-folder entries are NOT included: only file-shaped inventory rows are
    /// returned, since the sync handler manages folders implicitly via
    /// <see cref="IBackendManager.EnsureFolderAsync"/>. This is the per-folder
    /// building block the folder-by-folder sync uses to read the local-database diff
    /// baseline under <see cref="SyncRemoteState.UseLocalState"/> without ever
    /// materializing the whole inventory into memory.
    /// </remarks>
    /// <param name="folder">The relative path of the folder to list, or null/empty for the backend root.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    /// <returns>An async stream of <see cref="InventoryItem"/> rows that are direct children of the folder.</returns>
    public async IAsyncEnumerable<InventoryItem> GetInventoryItemsInFolderAsync(string? folder, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The query selects inventory rows that are direct children of the folder.
        // For the root (empty folder) a direct child has no '/' in its path. For a
        // nested folder a direct child's path is exactly "{folder}/{name}" with no
        // further '/'.
        //
        // The nested-folder branch asks for the prefix as a range: every path under
        // the folder starts with "{folder}/", and under the BINARY collation of the
        // column those are exactly the paths between "{folder}/" (inclusive) and
        // "{folder}0" (exclusive), '0' being the byte after '/'. SQLite answers a
        // range with a search on the UNIQUE index, and the comparison is byte-wise, so
        // "Docs" and "docs" are two folders and '%' or '_' in a folder name are just
        // characters. (A LIKE with a bound prefix is neither: it is case-insensitive
        // for ASCII by default and, with a computed pattern, a full table scan.) The
        // "no further '/'" check, which excludes sub-folder rows, is a filter over the
        // candidate range. This is called once per folder in the hot sync loop, so
        // keeping it index-backed matters for large trees. The root branch is
        // inherently a scan (it wants all rows without a '/'), but the UNIQUE index is
        // still used for an index-only scan.
        using var cmd = m_connection.CreateCommand();
        if (string.IsNullOrEmpty(folder))
        {
            // Root: direct children have no '/'.
            cmd.CommandText = @"SELECT ""RelativePath"", ""Size"", ""LastModified"", ""ContentHash"" FROM ""RemoteInventory"" WHERE ""RelativePath"" NOT LIKE '%/%';";
        }
        else
        {
            // Nested: path starts with "{folder}/" and has no further '/' after the
            // prefix.
            var lower = folder + "/";
            var upper = folder + "0";
            cmd.CommandText = @"
                SELECT ""RelativePath"", ""Size"", ""LastModified"", ""ContentHash""
                FROM ""RemoteInventory""
                WHERE ""RelativePath"" >= @lower AND ""RelativePath"" < @upper
                  AND instr(substr(""RelativePath"", length(@lower) + 1), '/') = 0;";
            // The prefix is measured by SQLite, which counts characters where C# counts
            // UTF-16 units: a character outside the BMP is one for substr and two for
            // string.Length.
            cmd.Parameters.AddWithValue("@lower", lower);
            cmd.Parameters.AddWithValue("@upper", upper);
        }

        await using var reader = await cmd.ExecuteReaderAsync(writeLog: false, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new InventoryItem
            {
                RelativePath = reader.GetString(0),
                Size = reader.GetInt64(1),
                LastModified = DateTime.Parse(reader.GetString(2)).ToUniversalTime(),
                ContentHash = await reader.IsDBNullAsync(3, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(3)
            };
        }
    }

    /// <summary>
    /// Gets a single pending operation by path, or null if no such row exists.
    /// </summary>
    public async Task<PendingOperationEntry?> GetPendingOperationAsync(string path, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"SELECT ""ID"", ""Path"", ""Operation"", ""Size"", ""Hash"", ""StartedAt"", ""Attempts"" FROM ""PendingOperation"" WHERE ""Path"" = @path;";
        cmd.Parameters.AddWithValue("@path", path);
        await using var reader = await cmd.ExecuteReaderAsync(writeLog: false, cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            return ReadPendingOperation(reader, cancellationToken);
        }

        return null;
    }

    /// <summary>
    /// A single row in the <c>RemoteInventory</c> observed-state cache.
    /// </summary>
    public sealed record InventoryItem
    {
        public required string RelativePath { get; set; } = "";
        public required long Size { get; set; }
        public required DateTime LastModified { get; set; }
        public required string? ContentHash { get; set; }
    }

    /// <summary>
    /// A single row in the <c>PendingOperation</c> intent journal.
    /// </summary>
    public sealed record PendingOperationEntry
    {
        public required long ID { get; set; }
        public required string Path { get; set; } = "";
        public required SyncOperation Operation { get; set; }
        public required long? Size { get; set; }
        public required string? Hash { get; set; }
        public required DateTime StartedAt { get; set; }
        public required int Attempts { get; set; }
    }

    /// <summary>
    /// Returns true if the <c>RemoteInventory</c> observed-state cache has any rows.
    /// </summary>
    public async Task<bool> HasAnyInventoryAsync(CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"SELECT COUNT(*) FROM ""RemoteInventory"";";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(writeLog: false, cancellationToken)) > 0;
    }

    /// <summary>
    /// Returns true if the <c>RemoteInventory</c> cache has any row below the folder,
    /// at any depth. Snapshot-style sync stores each snapshot's rows under the snapshot
    /// folder name, so this tells whether the cache describes a given snapshot.
    /// </summary>
    /// <param name="folder">The relative path of the folder; must not be empty.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    public async Task<bool> HasAnyInventoryBelowFolderAsync(string folder, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(folder))
            throw new ArgumentException("A folder is required", nameof(folder));

        // The same index-backed range as GetInventoryItemsInFolderAsync: every path
        // below the folder sorts between "{folder}/" and "{folder}0".
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"SELECT EXISTS(SELECT 1 FROM ""RemoteInventory"" WHERE ""RelativePath"" >= @lower AND ""RelativePath"" < @upper);";
        cmd.Parameters.AddWithValue("@lower", folder + "/");
        cmd.Parameters.AddWithValue("@upper", folder + "0");
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(writeLog: false, cancellationToken)) > 0;
    }

    /// <summary>
    /// Returns the names of the sub-folders directly below the folder that the
    /// <c>RemoteInventory</c> cache knows of. The cache holds file rows only, so a
    /// sub-folder is known when some file at any depth below it is cached.
    /// </summary>
    /// <param name="folder">The relative path of the folder, or null/empty for the backend root.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    /// <returns>The distinct sub-folder names.</returns>
    public async Task<IReadOnlyList<string>> GetInventorySubfolderNamesAsync(string? folder, CancellationToken cancellationToken)
    {
        // "rest" is the path below the folder; a row in a sub-folder has a '/' in it and
        // the sub-folder name is the part before that '/'. The nested branch uses the
        // same index-backed range as GetInventoryItemsInFolderAsync.
        using var cmd = m_connection.CreateCommand();
        if (string.IsNullOrEmpty(folder))
        {
            cmd.CommandText = @"
                SELECT DISTINCT substr(""RelativePath"", 1, instr(""RelativePath"", '/') - 1)
                FROM ""RemoteInventory""
                WHERE instr(""RelativePath"", '/') > 0;";
        }
        else
        {
            var lower = folder + "/";
            cmd.CommandText = @"
                SELECT DISTINCT substr(""Rest"", 1, instr(""Rest"", '/') - 1)
                FROM (
                    SELECT substr(""RelativePath"", length(@lower) + 1) AS ""Rest""
                    FROM ""RemoteInventory""
                    WHERE ""RelativePath"" >= @lower AND ""RelativePath"" < @upper
                )
                WHERE instr(""Rest"", '/') > 0;";
            cmd.Parameters.AddWithValue("@lower", lower);
            cmd.Parameters.AddWithValue("@upper", folder + "0");
        }

        var names = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(writeLog: false, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var name = reader.GetString(0);
            if (!string.IsNullOrEmpty(name))
                names.Add(name);
        }
        return names;
    }

    /// <summary>
    /// Removes every <c>RemoteInventory</c> row below the folder, at any depth, after
    /// the folder was deleted from the destination.
    /// </summary>
    /// <param name="folder">The relative path of the folder; must not be empty.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    public async Task RemoveInventoryBelowFolderAsync(string folder, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(folder))
            throw new ArgumentException("A folder is required", nameof(folder));

        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"DELETE FROM ""RemoteInventory"" WHERE ""RelativePath"" >= @lower AND ""RelativePath"" < @upper;";
        cmd.Parameters.AddWithValue("@lower", folder + "/");
        cmd.Parameters.AddWithValue("@upper", folder + "0");
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken);
    }

    /// <summary>
    /// Removes every <c>RemoteInventory</c> row that is not below the folder. After a
    /// completed snapshot-style sync only the newest snapshot is the baseline for the
    /// next run, so the rows of older and aborted snapshots are dropped.
    /// </summary>
    /// <param name="folder">The relative path of the folder to keep; must not be empty.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    public async Task RemoveInventoryOutsideFolderAsync(string folder, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(folder))
            throw new ArgumentException("A folder is required", nameof(folder));

        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"DELETE FROM ""RemoteInventory"" WHERE NOT (""RelativePath"" >= @lower AND ""RelativePath"" < @upper);";
        cmd.Parameters.AddWithValue("@lower", folder + "/");
        cmd.Parameters.AddWithValue("@upper", folder + "0");
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken);
    }

    /// <summary>
    /// Returns true if the <c>PendingOperation</c> intent journal has any rows,
    /// i.e. there are in-flight operations left over from a previous run that
    /// should be reconciled before proceeding.
    /// </summary>
    public async Task<bool> HasAnyPendingOperationsAsync(CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"SELECT COUNT(*) FROM ""PendingOperation"";";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(writeLog: false, cancellationToken)) > 0;
    }

    /// <summary>
    /// Enumerates every row in the <c>RemoteInventory</c> observed-state cache.
    /// </summary>
    public async IAsyncEnumerable<InventoryItem> GetInventoryAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"SELECT ""RelativePath"", ""Size"", ""LastModified"", ""ContentHash"" FROM ""RemoteInventory"";";
        await using var reader = await cmd.ExecuteReaderAsync(writeLog: false, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            yield return new InventoryItem
            {
                RelativePath = reader.GetString(0),
                Size = reader.GetInt64(1),
                LastModified = DateTime.Parse(reader.GetString(2)).ToUniversalTime(),
                ContentHash = await reader.IsDBNullAsync(3, cancellationToken) ? null : reader.GetString(3)
            };
        }
    }

    /// <summary>
    /// Enumerates every row in the <c>PendingOperation</c> intent journal, for
    /// reconciliation against a fresh remote listing on resume.
    /// </summary>
    public async IAsyncEnumerable<PendingOperationEntry> GetPendingOperationsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"SELECT ""ID"", ""Path"", ""Operation"", ""Size"", ""Hash"", ""StartedAt"", ""Attempts"" FROM ""PendingOperation"";";
        await using var reader = await cmd.ExecuteReaderAsync(writeLog: false, cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            yield return ReadPendingOperation(reader, cancellationToken);
        }
    }

    /// <summary>
    /// Logs a completed backend operation to the append-only <c>RemoteOperation</c> audit log,
    /// purging entries older than 30 days.
    /// </summary>
    public async Task LogRemoteOperationAsync(string operation, string path, string? data, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO ""RemoteOperation"" (""Timestamp"", ""Operation"", ""Path"", ""Data"")
            VALUES (@timestamp, @operation, @path, @data);
        ";
        cmd.Parameters.AddWithValue("@timestamp", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(DateTime.UtcNow));
        cmd.Parameters.AddWithValue("@operation", operation);
        cmd.Parameters.AddWithValue("@path", path);
        cmd.Parameters.AddWithValue("@data", (object?)data ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken);

        // Throttle the audit-log purge so we don't run a DELETE on every logged
        // operation. The RemoteOperationTimestamp index makes the purge itself cheap
        // when it does run; the throttle amortizes it to at most once per interval.
        var nowUtc = DateTime.UtcNow;
        if (nowUtc - m_lastAuditPurgeUtc >= AuditLogPurgeInterval)
        {
            m_lastAuditPurgeUtc = nowUtc;
            await PurgeLogDataAsync(nowUtc - AuditLogPurgeAge, cancellationToken);
        }
    }

    /// <summary>
    /// Purges audit-log entries older than the given threshold.
    /// </summary>
    public async Task PurgeLogDataAsync(DateTime threshold, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"DELETE FROM ""RemoteOperation"" WHERE ""Timestamp"" < @threshold;";
        cmd.Parameters.AddWithValue("@threshold", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(threshold));
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken);
    }

    /// <summary>
    /// Writes the result of a run to the <c>LogData</c> table, so it can be shown in the job log.
    /// The result is stored the way the backup database stores it, so the messages, warnings
    /// and errors are capped by the result serialization, and only their counts are complete.
    /// </summary>
    /// <param name="result">The result to write.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the result has been written.</returns>
    public async Task WriteResultsAsync(IBasicResults result, CancellationToken cancellationToken)
    {
        if (result is BasicResults basicResults && basicResults.EndTime.Ticks == 0)
            basicResults.EndTime = DateTime.UtcNow;

        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO ""LogData"" (""Timestamp"", ""Type"", ""Message"", ""Exception"")
            VALUES (@timestamp, @type, @message, NULL);
        ";
        cmd.Parameters.AddWithValue("@timestamp", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(DateTime.UtcNow));
        cmd.Parameters.AddWithValue("@type", Local.LocalDatabase.ResultLogType);
        cmd.Parameters.AddWithValue("@message", new JsonFormatSerializer().SerializeResults(result));
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken);
    }

    /// <summary>
    /// Gets the time of the newest run result in the <c>LogData</c> table, or <c>null</c>
    /// when no run has been recorded.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    public async Task<DateTime?> GetLastResultTimeAsync(CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"SELECT MAX(""Timestamp"") FROM ""LogData"" WHERE ""Type"" = @type;";
        cmd.Parameters.AddWithValue("@type", Local.LocalDatabase.ResultLogType);
        var value = await cmd.ExecuteScalarAsync(writeLog: false, cancellationToken);
        return value == null || value is DBNull
            ? null
            : Library.Utility.Utility.EPOCH.AddSeconds(Convert.ToInt64(value));
    }

    /// <summary>
    /// Purges run results from the <c>LogData</c> table that are older than the given threshold.
    /// </summary>
    /// <param name="threshold">The time before which results are purged.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    /// <returns>A task that completes when the results have been purged.</returns>
    public async Task PurgeResultsAsync(DateTime threshold, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = @"DELETE FROM ""LogData"" WHERE ""Timestamp"" < @threshold;";
        cmd.Parameters.AddWithValue("@threshold", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(threshold));
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken);
    }

    /// <summary>
    /// A handle to a temporary table created on the sync database. Disposing it drops
    /// the table. Used by the sync handler to hold large path/size lists off the heap
    /// on memory-constrained devices instead of materializing them in process memory.
    /// </summary>
    public sealed class TempTable : IAsyncDisposable
    {
        private readonly SqliteConnection m_connection;
        private readonly string m_name;
        private bool m_disposed;

        /// <summary>
        /// The name of the temporary table, suitable for use in SQL.
        /// </summary>
        public string Name => m_name;

        internal TempTable(SqliteConnection connection, string name)
        {
            m_connection = connection;
            m_name = name;
        }

        /// <inheritdoc/>
        public async ValueTask DisposeAsync()
        {
            if (m_disposed)
                return;
            m_disposed = true;
            try
            {
                using var cmd = m_connection.CreateCommand();
                cmd.CommandText = $@"DROP TABLE IF EXISTS ""{m_name}"";";
                await cmd.ExecuteNonQueryAsync(writeLog: false, default).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup; the temp table lives only for this run.
            }
        }
    }

    /// <summary>
    /// Creates a temporary table with the given column definition and returns a handle
    /// that drops it on dispose. The caller owns the table's lifetime.
    /// </summary>
    /// <param name="columnDefinition">The body of the CREATE TABLE statement, e.g. <c>"RelativePath TEXT NOT NULL"</c>.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    /// <returns>A <see cref="TempTable"/> handle.</returns>
    public async Task<TempTable> CreateTempTableAsync(string columnDefinition, CancellationToken cancellationToken)
    {
        var name = $"SyncTemp-{Library.Utility.Utility.GetHexGuid()}";
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = $@"CREATE TEMPORARY TABLE ""{name}"" ({columnDefinition});";
        await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken).ConfigureAwait(false);
        return new TempTable(m_connection, name);
    }

    /// <summary>
    /// Inserts rows into the four-column LocalFiles temp table in chunks, mirroring the
    /// <see cref="TemporaryDbValueList"/> chunked-insert approach so large file sets do
    /// not exceed SQLite's parameter limit. The caller drains its streaming source into a
    /// bounded buffer and flushes via this method so the whole local file set is never
    /// resident in process memory at once.
    /// </summary>
    /// <param name="tableName">The temp table to insert into. Must have the columns <c>RelativePath</c>, <c>AbsolutePath</c>, <c>Size</c>, <c>LastModified</c>.</param>
    /// <param name="values">The (relativePath, absolutePath, size, modifiedUtc) rows to insert.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    public async Task InsertLocalFilesAsync(string tableName, IEnumerable<(string RelativePath, string AbsolutePath, long Size, DateTime ModifiedUtc)> values, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        foreach (var slice in values.Chunk(Local.LocalDatabase.CHUNK_SIZE))
        {
            var parameterFragments = slice.Select((_, i) =>
            {
                var n = Library.Utility.Utility.FormatInvariantValue(i);
                return $"(@p{n}, @a{n}, @s{n}, @m{n})";
            }).ToArray();
            // INSERT OR IGNORE so the UNIQUE constraint on RelativePath deduplicates: the
            // first row seen for a path wins and later duplicates are silently skipped. The
            // table is expected to have a UNIQUE constraint on RelativePath for this to apply.
            var sql = $@"INSERT OR IGNORE INTO ""{tableName}"" (""RelativePath"", ""AbsolutePath"", ""Size"", ""LastModified"") VALUES {string.Join(", ", parameterFragments)};";
            cmd.SetCommandAndParameters(sql);
            for (int i = 0; i < slice.Length; i++)
            {
                var n = Library.Utility.Utility.FormatInvariantValue(i);
                cmd.SetParameterValue($"@p{n}", slice[i].RelativePath);
                cmd.SetParameterValue($"@a{n}", slice[i].AbsolutePath);
                cmd.SetParameterValue($"@s{n}", slice[i].Size);
                cmd.SetParameterValue($"@m{n}", slice[i].ModifiedUtc.ToString("O"));
            }
            await cmd.ExecuteNonQueryAsync(writeLog: false, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A row from the computed sync plan, describing one local file and the operation
    /// to perform against the remote destination.
    /// </summary>
    public sealed record SyncPlanRow
    {
        /// <summary>The relative path on the remote destination.</summary>
        public required string RelativePath { get; set; }
        /// <summary>The absolute path of the local source file to upload from.</summary>
        public required string AbsolutePath { get; set; }
        /// <summary>The size of the local source file.</summary>
        public required long Size { get; set; }
        /// <summary>The last-modified time (UTC) of the local source file.</summary>
        public required DateTime LastModifiedUtc { get; set; }
        /// <summary>The operation to perform.</summary>
        public required SyncOperation Operation { get; set; }
        /// <summary>
        /// The content hash from the remote inventory, when present. Only populated for
        /// <see cref="SyncOperation.Update"/> rows when the remote inventory actually
        /// stored a hash; null otherwise.
        /// </summary>
        public required string? RemoteContentHash { get; set; }

        /// <summary>
        /// True when this update row was emitted only because a hash re-check was
        /// requested (size and mtime are unchanged but a remote hash exists). The
        /// caller must compute the local hash and skip the upload if it matches the
        /// <see cref="RemoteContentHash"/>; otherwise it performs a real update.
        /// </summary>
        public bool HashRecheckOnly { get; set; }
    }

    /// <summary>
    /// Streams the upload portion of the sync plan: local files that are not present in
    /// the remote inventory. This is the <c>LEFT JOIN ... WHERE remote IS NULL</c> half
    /// of the diff, computed in the database so neither side has to be resident in memory.
    /// </summary>
    /// <param name="localFilesTable">The temp table populated with local entries.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    /// <returns>An async stream of <see cref="SyncPlanRow"/> rows.</returns>
    public async IAsyncEnumerable<SyncPlanRow> GetUploadPlanAsync(string localFilesTable, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = $@"
            SELECT lf.""RelativePath"", lf.""AbsolutePath"", lf.""Size"", lf.""LastModified""
            FROM ""{localFilesTable}"" lf
            LEFT JOIN ""RemoteInventory"" ri ON ri.""RelativePath"" = lf.""RelativePath""
            WHERE ri.""RelativePath"" IS NULL
            ORDER BY lf.""RelativePath"";
        ";
        await using var reader = await cmd.ExecuteReaderAsync(writeLog: false, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new SyncPlanRow
            {
                RelativePath = reader.GetString(0),
                AbsolutePath = reader.GetString(1),
                Size = reader.GetInt64(2),
                LastModifiedUtc = DateTime.Parse(reader.GetString(3)).ToUniversalTime(),
                Operation = SyncOperation.Upload,
                RemoteContentHash = null
            };
        }
    }

    /// <summary>
    /// Streams the update portion of the sync plan: local files that are present in
    /// the remote inventory but whose size or last-modified time differs. When
    /// <paramref name="verifyHash"/> is set, rows whose size and mtime are unchanged
    /// but whose remote inventory carries a content hash are also emitted, so the
    /// caller can re-check the hash against the local file's current content. A
    /// listing rebuild stores a null <c>ContentHash</c>, so those rows are naturally
    /// excluded unless the inventory actually has a hash to compare against.
    /// </summary>
    /// <param name="localFilesTable">The temp table populated with local entries.</param>
    /// <param name="verifyHash">Whether hash-based comparison is requested by the user.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    /// <returns>An async stream of <see cref="SyncPlanRow"/> rows.</returns>
    public async IAsyncEnumerable<SyncPlanRow> GetUpdatePlanAsync(string localFilesTable, bool verifyHash, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The hash-recheck branch emits rows where size is unchanged and the local
        // mtime is not newer than the remote (i.e. remote >= local), matching the
        // original in-memory diff which only flagged a hash mismatch when the size was
        // equal and the local file was NOT newer than the remote. Including the
        // local-older case here is important: a backend may stamp the remote file with
        // a later mtime than the local source, and the original code still hash-checked
        // such rows. These rows may turn out to be unchanged once the local hash is
        // computed; the caller is responsible for skipping them in that case.
        var hashClause = verifyHash
            ? @" OR (ri.""Size"" = lf.""Size"" AND ri.""LastModified"" >= lf.""LastModified"" AND ri.""ContentHash"" IS NOT NULL)"
            : string.Empty;
        using var cmd = m_connection.CreateCommand();
        // HashRecheckOnly is true when the row was emitted solely because of the hash
        // clause: size is equal AND the remote mtime is not older than the local mtime
        // (so neither the size-differ nor the local-newer clauses matched). The caller
        // uses this flag to decide whether to compute the local hash before uploading.
        cmd.CommandText = $@"
            SELECT lf.""RelativePath"", lf.""AbsolutePath"", lf.""Size"", lf.""LastModified"", ri.""ContentHash"",
                   (ri.""Size"" = lf.""Size"" AND ri.""LastModified"" >= lf.""LastModified"") AS ""HashOnly""
            FROM ""{localFilesTable}"" lf
            INNER JOIN ""RemoteInventory"" ri ON ri.""RelativePath"" = lf.""RelativePath""
            WHERE ri.""Size"" <> lf.""Size""
               OR ri.""LastModified"" < lf.""LastModified""
               {hashClause}
            ORDER BY lf.""RelativePath"";
        ";
        await using var reader = await cmd.ExecuteReaderAsync(writeLog: false, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new SyncPlanRow
            {
                RelativePath = reader.GetString(0),
                AbsolutePath = reader.GetString(1),
                Size = reader.GetInt64(2),
                LastModifiedUtc = DateTime.Parse(reader.GetString(3)).ToUniversalTime(),
                Operation = SyncOperation.Update,
                RemoteContentHash = await reader.IsDBNullAsync(4, cancellationToken).ConfigureAwait(false) ? null : reader.GetString(4),
                HashRecheckOnly = reader.GetBoolean(5)
            };
        }
    }

    /// <summary>
    /// Streams the delete portion of the sync plan: remote inventory entries that have
    /// no matching local file and no outstanding pending-operation intent row. Pending
    /// uploads/updates are excluded here so a delete never races its own upload; those
    /// paths are reconciled via the intent journal instead.
    /// </summary>
    /// <param name="localFilesTable">The temp table populated with local entries.</param>
    /// <param name="cancellationToken">Cancellation token to monitor for cancellation requests.</param>
    /// <returns>An async stream of <see cref="SyncPlanRow"/> rows (with <see cref="SyncOperation.Delete"/> and empty <see cref="SyncPlanRow.AbsolutePath"/>).</returns>
    public async IAsyncEnumerable<SyncPlanRow> GetDeletePlanAsync(string localFilesTable, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = $@"
            SELECT ri.""RelativePath"", ri.""Size"", ri.""LastModified""
            FROM ""RemoteInventory"" ri
            LEFT JOIN ""{localFilesTable}"" lf ON lf.""RelativePath"" = ri.""RelativePath""
            LEFT JOIN ""PendingOperation"" po ON po.""Path"" = ri.""RelativePath""
            WHERE lf.""RelativePath"" IS NULL
              AND po.""Path"" IS NULL
            ORDER BY ri.""RelativePath"";
        ";
        await using var reader = await cmd.ExecuteReaderAsync(writeLog: false, cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new SyncPlanRow
            {
                RelativePath = reader.GetString(0),
                AbsolutePath = string.Empty,
                Size = reader.GetInt64(1),
                LastModifiedUtc = DateTime.Parse(reader.GetString(2)).ToUniversalTime(),
                Operation = SyncOperation.Delete,
                RemoteContentHash = null
            };
        }
    }

    /// <summary>
    /// Returns the count of rows in the given temp table, for plan logging.
    /// </summary>
    public async Task<long> CountRowsAsync(string tableName, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = $@"SELECT COUNT(*) FROM ""{tableName}"";";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(writeLog: false, cancellationToken).ConfigureAwait(false), null);
    }

    /// <summary>
    /// Counts the upload portion of the sync plan: local files absent from the remote
    /// inventory. Used for the plan summary log without materializing the rows.
    /// </summary>
    public async Task<long> CountUploadPlanAsync(string localFilesTable, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = $@"
            SELECT COUNT(*)
            FROM ""{localFilesTable}"" lf
            LEFT JOIN ""RemoteInventory"" ri ON ri.""RelativePath"" = lf.""RelativePath""
            WHERE ri.""RelativePath"" IS NULL;
        ";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(writeLog: false, cancellationToken).ConfigureAwait(false), null);
    }

    /// <summary>
    /// Counts the update portion of the sync plan, mirroring <see cref="GetUpdatePlanAsync"/>.
    /// </summary>
    public async Task<long> CountUpdatePlanAsync(string localFilesTable, bool verifyHash, CancellationToken cancellationToken)
    {
        var hashClause = verifyHash
            ? @" OR (ri.""Size"" = lf.""Size"" AND ri.""LastModified"" >= lf.""LastModified"" AND ri.""ContentHash"" IS NOT NULL)"
            : string.Empty;
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = $@"
            SELECT COUNT(*)
            FROM ""{localFilesTable}"" lf
            INNER JOIN ""RemoteInventory"" ri ON ri.""RelativePath"" = lf.""RelativePath""
            WHERE ri.""Size"" <> lf.""Size""
               OR ri.""LastModified"" < lf.""LastModified""
               {hashClause};
        ";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(writeLog: false, cancellationToken).ConfigureAwait(false), null);
    }

    /// <summary>
    /// Counts the delete portion of the sync plan, mirroring <see cref="GetDeletePlanAsync"/>.
    /// </summary>
    public async Task<long> CountDeletePlanAsync(string localFilesTable, CancellationToken cancellationToken)
    {
        using var cmd = m_connection.CreateCommand();
        cmd.CommandText = $@"
            SELECT COUNT(*)
            FROM ""RemoteInventory"" ri
            LEFT JOIN ""{localFilesTable}"" lf ON lf.""RelativePath"" = ri.""RelativePath""
            LEFT JOIN ""PendingOperation"" po ON po.""Path"" = ri.""RelativePath""
            WHERE lf.""RelativePath"" IS NULL
              AND po.""Path"" IS NULL;
        ";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(writeLog: false, cancellationToken).ConfigureAwait(false), null);
    }

    /// <summary>
    /// Maps a backup-flavored <see cref="RemoteVolumeState"/> onto the sync intent journal.
    /// </summary>
    /// <remarks>
    /// The <see cref="IBackendManagerDatabase"/> interface was designed around the backup
    /// database's rich volume state machine. Sync only cares about two of those states,
    /// so this method translates the relevant ones into <see cref="SyncOperation"/> intent
    /// rows and ignores the states that have no sync meaning.
    /// </remarks>
    private static SyncOperation? MapToSyncOperation(RemoteVolumeState state)
        => state switch
        {
            RemoteVolumeState.Uploading => SyncOperation.Upload,
            RemoteVolumeState.Deleting => SyncOperation.Delete,
            // Uploaded/Verified/Temporary/Deleted are backup-internal states that have
            // no meaning for the sync intent journal; the sync handler records its own
            // intent rows directly and does not rely on these.
            _ => null
        };

    /// <summary>
    /// Updates the intent journal in response to a backend-manager-flushed volume update.
    /// Maps the backup <see cref="RemoteVolumeState"/> onto a <see cref="SyncOperation"/>
    /// where possible; states with no sync meaning are no-ops.
    /// </summary>
    public Task UpdateRemoteVolumeAsync(string name, RemoteVolumeState state, long size, string? hash, CancellationToken cancellationToken)
    {
        var op = MapToSyncOperation(state);
        if (!op.HasValue)
            return Task.CompletedTask;
        return UpsertPendingOperationAsync(name, op.Value, size <= 0 ? (long?)null : size, hash, cancellationToken);
    }

    /// <summary>
    /// Updates the intent journal in response to a backend-manager-flushed volume update.
    /// The backup-specific parameters (<paramref name="suppressCleanup"/>,
    /// <paramref name="deleteGraceTime"/>, <paramref name="setArchived"/>) have no sync
    /// meaning and are ignored.
    /// </summary>
    public Task UpdateRemoteVolumeAsync(string name, RemoteVolumeState state, long size, string? hash, bool suppressCleanup, TimeSpan deleteGraceTime, bool? setArchived, CancellationToken cancellationToken)
        => UpdateRemoteVolumeAsync(name, state, size, hash, cancellationToken);

    /// <summary>
    /// Renames a remote file in both the observed-state cache and the intent journal,
    /// preserving the in-flight operation (if any) under the new name.
    /// </summary>
    public async Task RenameRemoteFileAsync(string oldname, string newname, CancellationToken cancellationToken)
    {
        var item = await GetInventoryItemAsync(oldname, cancellationToken);
        if (item != null)
        {
            await RemoveInventoryAsync(oldname, cancellationToken);
            await UpsertInventoryAsync(newname, item.Size, item.LastModified, item.ContentHash, cancellationToken);
        }
        else
        {
            // Keep behavior: ensure the old name is gone and a placeholder exists under the new name.
            await RemoveInventoryAsync(oldname, cancellationToken);
            await UpsertInventoryAsync(newname, 0, DateTime.UtcNow, null, cancellationToken);
        }

        var pending = await GetPendingOperationAsync(oldname, cancellationToken);
        if (pending != null)
        {
            await RemovePendingOperationAsync(oldname, cancellationToken);
            await UpsertPendingOperationAsync(newname, pending.Operation, pending.Size, pending.Hash, cancellationToken);
        }
    }

    /// <summary>
    /// Removes the given paths from the intent journal. Used by the backend manager
    /// flush path to drop intent rows once the corresponding operation has been
    /// confirmed on the remote destination.
    /// </summary>
    public async Task RemoveRemoteVolumesAsync(IEnumerable<string> names, CancellationToken cancellationToken)
    {
        foreach (var name in names)
            await RemovePendingOperationAsync(name, cancellationToken);
    }

    /// <summary>
    /// Commits the current transaction.
    /// </summary>
    /// <remarks>
    /// This is a no-op for the sync database: callers that need atomic multi-statement
    /// writes use <see cref="ExecuteInTransactionAsync"/>, which manages its own
    /// transaction. This method exists only to satisfy the
    /// <see cref="IBackendManagerDatabase"/> contract shared with the backup database,
    /// whose backend-manager flush path calls it after removing deleted volumes.
    /// </remarks>
    public Task CommitAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Reads a <see cref="PendingOperationEntry"/> from the current row of a data reader.
    /// </summary>
    private static PendingOperationEntry ReadPendingOperation(SqliteDataReader reader, CancellationToken cancellationToken)
    {
        return new PendingOperationEntry
        {
            ID = reader.GetInt64(0),
            Path = reader.GetString(1),
            Operation = (SyncOperation)Enum.Parse(typeof(SyncOperation), reader.GetString(2)),
            Size = reader.IsDBNull(3) ? null : reader.GetInt64(3),
            Hash = reader.IsDBNull(4) ? null : reader.GetString(4),
            StartedAt = Library.Utility.Utility.EPOCH.AddSeconds(reader.GetInt64(5)),
            Attempts = reader.GetInt32(6)
        };
    }

    public void Dispose()
    {
        m_connection.Dispose();
    }
}
