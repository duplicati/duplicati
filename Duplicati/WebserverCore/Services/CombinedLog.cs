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
using System.Data;
using Duplicati.Library.Main.Database;
using Duplicati.WebserverCore.Dto;

namespace Duplicati.WebserverCore.Services;

/// <summary>
/// Reads the log of a backup together with the entries of the server log for that backup,
/// as one list, the newest first (#1152)
/// </summary>
public static class CombinedLog
{
    /// <summary>
    /// The source of the entries from the log of the backup
    /// </summary>
    public const string BackupSource = "Backup";

    /// <summary>
    /// The source of the entries from the server log
    /// </summary>
    public const string ServerSource = "Server";

    /// <summary>
    /// A log the combined log reads from
    /// </summary>
    /// <param name="Before">Returns at most the given number of entries older than the given time, the newest first, or the newest entries if no time is given</param>
    /// <param name="At">Returns all entries written at the given time</param>
    public sealed record Source(Func<long?, int, IEnumerable<CombinedLogEntryDto>> Before, Func<long, IEnumerable<CombinedLogEntryDto>> At);

    /// <summary>
    /// Reads one page of the combined log. The entries are paged by time, and a page always holds all
    /// entries of the second it ends at, so a second is never split between two pages; such a page
    /// can be longer than the page size.
    /// </summary>
    /// <param name="sources">The logs to read</param>
    /// <param name="before">The offset from the previous page: only entries older than it are read. Null for the first page</param>
    /// <param name="pagesize">The number of entries to read</param>
    /// <returns>The entries, the newest first, and the offset of the next page, or null if there are no older entries</returns>
    public static (CombinedLogEntryDto[] Entries, long? NextOffset) ReadPage(IReadOnlyList<Source> sources, long? before, int pagesize)
    {
        // One more than the page size, to know whether older entries remain
        var read = sources.SelectMany(x => x.Before(before, pagesize + 1)).ToList();
        var merged = Sort(read).ToList();
        if (merged.Count <= pagesize)
            return (merged.ToArray(), null);

        // Cut at the second of the last entry that fits, and give all entries of that second
        var cut = merged[pagesize - 1].Timestamp;
        var page = merged.Where(x => x.Timestamp > cut)
            .Concat(sources.SelectMany(x => x.At(cut)));
        return (Sort(page).ToArray(), cut);
    }

    /// <summary>
    /// Sorts entries the newest first, and entries of the same second in a fixed order
    /// </summary>
    private static IEnumerable<CombinedLogEntryDto> Sort(IEnumerable<CombinedLogEntryDto> entries)
        => entries.OrderByDescending(x => x.Timestamp)
            .ThenBy(x => x.Source, StringComparer.Ordinal)
            .ThenByDescending(x => x.ID);

    /// <summary>
    /// Reads entries of the log of a backup, from its database
    /// </summary>
    /// <param name="cmd">A command on the database of the backup, which has a <c>LogData</c> table</param>
    /// <param name="before">Only entries older than this time, or null</param>
    /// <param name="at">Only entries written at this time, or null</param>
    /// <param name="limit">The most entries to read, or null for all</param>
    /// <returns>The entries, the newest first</returns>
    public static List<CombinedLogEntryDto> ReadBackupLog(IDbCommand cmd, long? before, long? at, int? limit)
    {
        // The log of a sync job has no operation IDs
        var hasOperation = HasColumn(cmd, "LogData", "OperationID");
        return Read(cmd, @"SELECT ""ID"", ""Timestamp"", ""Type"", ""Message"", ""Exception""" + (hasOperation ? @", ""OperationID""" : "") + @" FROM ""LogData""",
            null, before, at, limit,
            r => new CombinedLogEntryDto(BackupSource, r.GetInt64(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetInt64(0),
                hasOperation && !r.IsDBNull(5) ? r.GetInt64(5) : null));
    }

    /// <summary>
    /// Reads the entries of the server log for a backup, from the server database
    /// </summary>
    /// <param name="cmd">A command on the server database</param>
    /// <param name="backupId">The ID of the backup</param>
    /// <param name="before">Only entries older than this time, or null</param>
    /// <param name="at">Only entries written at this time, or null</param>
    /// <param name="limit">The most entries to read, or null for all</param>
    /// <returns>The entries, the newest first</returns>
    public static List<CombinedLogEntryDto> ReadServerLog(IDbCommand cmd, long backupId, long? before, long? at, int? limit)
        => Read(cmd, @"SELECT ""rowid"", ""Timestamp"", ""Message"", ""Exception"" FROM ""ErrorLog""",
            backupId, before, at, limit,
            r => new CombinedLogEntryDto(ServerSource, r.GetInt64(1), "Error", r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetInt64(0), null));

    private static List<CombinedLogEntryDto> Read(IDbCommand cmd, string select, long? backupId, long? before, long? at, int? limit, Func<IDataReader, CombinedLogEntryDto> map)
    {
        cmd.Parameters.Clear();
        var conditions = new List<string>();
        if (backupId != null)
        {
            conditions.Add(@"""BackupID"" = @BackupID");
            cmd.AddNamedParameter("BackupID", backupId.Value);
        }
        if (before != null)
        {
            conditions.Add(@"""Timestamp"" < @Before");
            cmd.AddNamedParameter("Before", before.Value);
        }
        if (at != null)
        {
            conditions.Add(@"""Timestamp"" = @At");
            cmd.AddNamedParameter("At", at.Value);
        }

        cmd.CommandText = select
            + (conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "")
            + @" ORDER BY ""Timestamp"" DESC, ""rowid"" DESC"
            + (limit != null ? $" LIMIT {limit.Value}" : "");

        try
        {
            var result = new List<CombinedLogEntryDto>();
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                    result.Add(map(reader));
            return result;
        }
        finally
        {
            cmd.Parameters.Clear();
        }
    }

    private static bool HasColumn(IDbCommand cmd, string table, string column)
    {
        cmd.Parameters.Clear();
        cmd.CommandText = $@"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE ""name"" = @Column";
        cmd.AddNamedParameter("Column", column);
        try
        {
            return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
        }
        finally
        {
            cmd.Parameters.Clear();
        }
    }
}
