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
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Utility;
using Duplicati.Library.Interface;
using Microsoft.Data.Sqlite;
using System.Threading;
using System.Runtime.CompilerServices;
using Duplicati.Library.Logging;

namespace Duplicati.Library.Main.Database.Local
{
    /// <summary>
    /// A local database that stores file lists and filesets.
    /// </summary>
    internal class LocalListDatabase : LocalDatabase
    {
        private static readonly string LOGTAG = Log.LogTagFromType<LocalListDatabase>();

        /// <summary>
        /// Metadata JSON keys that are searched when SearchMetadata is enabled.
        /// </summary>
        private static readonly string[] METADATA_SEARCH_KEYS =
        [
            "o365:Name",
            "o365:DisplayName",
            "o365:Type",
            "gsuite:Name",
            "gsuite:DisplayName",
            "gsuite:SpaceName",
            "gsuite:Type"
        ];

        /// <summary>
        /// Creates a new instance of the LocalListDatabase.
        /// </summary>
        /// <param name="path">The path to the database file.</param>
        /// <param name="dbnew">An optional existing database instance to use. Used to mimic constructor chaining.</param>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited contains a new instance of LocalListDatabase.</returns>
        public static async Task<LocalListDatabase> CreateAsync(string path, LocalListDatabase? dbnew, CancellationToken token)
        {
            dbnew ??= new LocalListDatabase();

            dbnew = (LocalListDatabase)
                await CreateLocalDatabaseAsync(path, "List", false, dbnew, token)
                    .ConfigureAwait(false);
            dbnew.ShouldCloseConnection = true;

            return dbnew;
        }

        /// <summary>
        /// Interface for file versions.
        /// </summary>
        public interface IFileversion
        {
            /// <summary>
            /// Gets the path of the file, or null if not available.
            /// </summary>
            string? Path { get; }
            /// <summary>
            /// Asynchronously retrieves the sizes of the file versions.
            /// </summary>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>An asynchronous enumerable of file sizes.</returns>
            IAsyncEnumerable<long> SizesAsync(CancellationToken token);
        }

        /// <summary>
        /// Interface for filesets.
        /// </summary>
        public interface IFileset
        {
            /// <summary>
            /// Gets the version of the fileset.
            /// </summary>
            long Version { get; }
            /// <summary>
            /// Gets or sets a value indicating whether the fileset is a full backup.
            /// </summary>
            int IsFullBackup { get; set; }
            /// <summary>
            /// Gets the timestamp of the fileset.
            /// </summary>
            DateTime Time { get; }
            /// <summary>
            /// Gets the count of files in the fileset.
            /// </summary>
            long FileCount { get; }
            /// <summary>
            /// Gets the total sizes of files in the fileset.
            /// </summary>
            long FileSizes { get; }
            /// <summary>
            /// Gets the label assigned to the fileset, or null if no label is set.
            /// </summary>
            string? Label { get; }
            /// <summary>
            /// Gets the number of source paths left out of the fileset, or null if it is not recorded.
            /// </summary>
            long? SkippedPaths { get; }
            /// <summary>
            /// Gets the number of source paths in the fileset that had a problem, or null if it is not recorded.
            /// </summary>
            long? IncompletePaths { get; }
        }

        /// <summary>
        /// Interface for managing file sets in the local database.
        /// </summary>
        public interface IFileSets : IDisposable, IAsyncDisposable
        {
            /// <summary>
            /// Gets all of the filesets in the database as an asynchronous enumerable, including file count and total size.
            /// </summary>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>An asynchronous enumerable of filesets.</returns>
            IAsyncEnumerable<IFileset> SetsAsync(CancellationToken token);
            /// <summary>
            /// Gets all of the filesets in the database as an asynchronous enumerable, omitting file count and total size.
            /// </summary>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>An asynchronous enumerable of filesets.</returns>
            IAsyncEnumerable<IFileset> QuickSetsAsync(CancellationToken token);
            /// <summary>
            /// Gets the files in the filesets that match the provided filter as an asynchronous enumerable.
            /// </summary>
            /// <param name="filter">The filter to apply to the files.</param>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>An asynchronous enumerable of file versions representing the selected files.</returns>
            IAsyncEnumerable<IFileversion> SelectFilesAsync(IFilter filter, CancellationToken token);
            /// <summary>
            /// Gets the largest prefix of files in the filesets that match the provided filter as an asynchronous enumerable.
            /// </summary>
            /// <param name="filter">The filter to apply to the files.</param>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>An asynchronous enumerable of file versions representing the largest prefix.</returns>
            IAsyncEnumerable<IFileversion> GetLargestPrefixAsync(IFilter filter, CancellationToken token);
            /// <summary>
            /// Selects the contents of a folder in the filesets that match the provided filter as an asynchronous enumerable.
            /// </summary>
            /// <param name="filter">The filter to apply to the folder contents.</param>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>An asynchronous enumerable of file versions representing the folder contents.</returns>
            IAsyncEnumerable<IFileversion> SelectFolderContentsAsync(IFilter filter, CancellationToken token);
            /// <summary>
            /// Deletes all filesets except the most recent one.
            /// </summary>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>A task that completes when the filesets have been deleted.</returns>
            Task TakeFirstAsync(CancellationToken token);
        }

        /// <summary>
        /// Creates a new instance of the <see cref="FileSets"/> class implementing the <see cref="IFileSets"> interface.
        /// </summary>
        private class FileSets : IFileSets
        {
            /// <summary>
            /// The database instance to execute commands against.
            /// </summary>
            private LocalDatabase m_db = null!;
            /// <summary>
            /// The name of the temporary table used to store filesets.
            /// </summary>
            private string m_tablename = null!;
            /// <summary>
            /// An array of key-value pairs representing filesets, where the key is the fileset ID and the value is the timestamp.
            /// </summary>
            private KeyValuePair<long, DateTime>[] m_filesets = [];

            /// <summary>
            /// Private constructor to prevent instantiation without using CreateAsync.
            /// </summary>
            [Obsolete("Calling this constructor will throw an exception. Use CreateAsync instead.")]
            public FileSets(LocalListDatabase owner, DateTime time, long[] versions)
            {
                throw new NotSupportedException("Use CreateAsync instead.");
            }

            /// <summary>
            /// Private constructor to prevent instantiation without using CreateAsync.
            /// </summary>
            private FileSets() { }

            /// <summary>
            /// Asynchronously creates a new instance of the <see cref="FileSets"/> class.
            /// </summary>
            /// <param name="owner">The owner database instance.</param>
            /// <param name="time">The time to filter filesets by.</param>
            /// <param name="versions">An array of versions to filter filesets by.</param>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>A task that when awaited contains a new instance of <see cref="FileSets"/>.</returns>
            public static async Task<FileSets> CreateAsync(LocalListDatabase owner, DateTime time, long[] versions, CancellationToken token)
            {
                var fs = new FileSets
                {
                    m_db = owner,
                    m_filesets = await owner
                        .FilesetTimesAsync(token)
                        .ToArrayAsync(cancellationToken: token)
                        .ConfigureAwait(false),
                    m_tablename = $"Filesets-{Library.Utility.Utility.GetHexGuid()}"
                };
                var (Query, Values) = await owner.GetFilelistWhereClauseAsync(time, versions, fs.m_filesets, false, token)
                    .ConfigureAwait(false);

                await using (var cmd = fs.m_db.Connection.CreateCommand())
                {
                    await cmd.ExecuteNonQueryAsync($@"
                        CREATE TEMPORARY TABLE ""{fs.m_tablename}"" AS
                        SELECT DISTINCT
                            ""ID"" AS ""FilesetID"",
                            ""IsFullBackup"" AS ""IsFullBackup"",
                            ""Timestamp"" AS ""Timestamp"",
                            ""Label"" AS ""Label"",
                            ""SkippedPaths"" AS ""SkippedPaths"",
                            ""IncompletePaths"" AS ""IncompletePaths""
                        FROM ""Fileset"" {Query}
                    ", Values, token)
                        .ConfigureAwait(false);

                    await cmd.ExecuteNonQueryAsync($@"
                        CREATE INDEX ""{fs.m_tablename}_FilesetIDTimestampIndex""
                        ON ""{fs.m_tablename}"" (
                            ""FilesetID"",
                            ""Timestamp"" DESC
                        )
                    ", token)
                        .ConfigureAwait(false);
                }

                return fs;
            }

            /// <summary>
            /// Internal class representing a fileset.
            /// </summary>
            private class Fileset : IFileset
            {
                /// <summary>
                /// The backup version this fileset is part of.
                /// </summary>
                public long Version { get; private set; }
                /// <summary>
                /// Indicates whether this fileset is a full backup (1) or a partial backup (0).
                /// </summary>
                public int IsFullBackup { get; set; }
                /// <summary>
                /// The timestamp of the fileset, indicating when it was created.
                /// </summary>
                public DateTime Time { get; private set; }
                /// <summary>
                /// The count of files in this fileset.
                /// </summary>
                public long FileCount { get; private set; }
                /// <summary>
                /// The total sizes of files in this fileset.
                /// </summary>
                public long FileSizes { get; private set; }
                /// <summary>
                /// The label assigned to this fileset, if any.
                /// </summary>
                public string? Label { get; private set; }
                /// <summary>
                /// The number of source paths left out of this fileset, if recorded.
                /// </summary>
                public long? SkippedPaths { get; private set; }
                /// <summary>
                /// The number of source paths in this fileset that had a problem, if recorded.
                /// </summary>
                public long? IncompletePaths { get; private set; }

                /// <summary>
                /// Initializes a new instance of the <see cref="Fileset"/> class.
                /// </summary>
                /// <param name="version">The backup version of the fileset.</param>
                /// <param name="isFullBackup">Indicates whether this fileset is a full backup (1) or a partial backup (0).</param>
                /// <param name="time">The timestamp of the fileset, indicating when it was created.</param>
                /// <param name="filecount">The count of files in this fileset.</param>
                /// <param name="filesizes">The total sizes of files in this fileset.</param>
                /// <param name="label">The label assigned to the fileset, if any.</param>
                /// <param name="skippedPaths">The number of source paths left out of the fileset, if recorded.</param>
                /// <param name="incompletePaths">The number of source paths in the fileset that had a problem, if recorded.</param>
                public Fileset(long version, int isFullBackup, DateTime time, long filecount, long filesizes, string? label, long? skippedPaths, long? incompletePaths)
                {
                    Version = version;
                    IsFullBackup = isFullBackup;
                    Time = time;
                    FileCount = filecount;
                    FileSizes = filesizes;
                    Label = label;
                    SkippedPaths = skippedPaths;
                    IncompletePaths = incompletePaths;
                }
            }

            /// <summary>
            /// Implementation of the <see cref="IFileversion"/>  interface.
            /// </summary>
            private class Fileversion : IFileversion
            {
                /// <summary>
                /// The SqliteDataReader used to read file version data.
                /// </summary>
                private readonly SqliteDataReader m_reader;
                /// <summary>
                /// The path of the file, or null if not available.
                /// </summary>
                public string? Path { get; private set; }
                /// <summary>
                /// Indicates whether there are more file versions to read.
                /// </summary>
                public bool More { get; private set; }

                /// <summary>
                /// Initializes a new instance of the <see cref="Fileversion"/> class.
                /// </summary>
                /// <param name="reader">The SqliteDataReader used to read file version data.</param>
                public Fileversion(SqliteDataReader reader)
                {
                    m_reader = reader;
                    Path = reader.ConvertValueToString(0);
                    More = true;
                }

                /// <inheritdoc />
                public async IAsyncEnumerable<long> SizesAsync([EnumeratorCancellation] CancellationToken token)
                {
                    while (More && Path == m_reader.ConvertValueToString(0))
                    {
                        yield return m_reader.ConvertValueToInt64(1, -1);
                        More = await m_reader.ReadAsync(token).ConfigureAwait(false);
                    }
                }
            }

            /// <summary>
            /// Internal class representing a fixed file version with no sizes.
            /// </summary>
            private class FileversionFixed : IFileversion
            {
                /// <inheritdoc/>
                public string? Path { get; internal set; }
                /// <inheritdoc/>
                public IAsyncEnumerable<long> SizesAsync(CancellationToken token) => AsyncEnumerable.Empty<long>();
            }

            /// <inheritdoc />
            public IAsyncEnumerable<IFileversion> GetLargestPrefixAsync(IFilter filter, CancellationToken token)
            {
                return GetLargestPrefixAsync(filter, null, token);
            }

            /// <summary>
            /// Recursively finds the largest prefix of files in the filesets that match the provided filter.
            /// </summary>
            /// <param name="filter"> The filter to apply to the files.</param>
            /// <param name="prefixrule">The prefix rule to apply, or null if no prefix rule is specified.</param>
            /// <param name="token"> A cancellation token to cancel the operation.</param>
            /// <returns>An asynchronous enumerable of file versions representing the largest prefix.</returns>
            private async IAsyncEnumerable<IFileversion> GetLargestPrefixAsync(IFilter filter, string? prefixrule, [EnumeratorCancellation] CancellationToken token)
            {
                await using var tmpnames = await FilteredFilenameTable
                    .CreateFilteredFilenameTableAsync(m_db, filter, token)
                    .ConfigureAwait(false);
                await using var cmd = m_db.Connection.CreateCommand();
                //First we trim the filelist to exclude filenames not found in any of the filesets
                await cmd.ExecuteNonQueryAsync($@"
                        DELETE FROM ""{tmpnames.Tablename}""
                        WHERE ""Path"" NOT IN (
                            SELECT DISTINCT ""Path""
                            FROM
                                ""File"",
                                ""FilesetEntry""
                            WHERE
                                ""FilesetEntry"".""FileID"" = ""File"".""ID""
                                AND ""FilesetEntry"".""FilesetID"" IN (
                                    SELECT ""FilesetID""
                                    FROM ""{m_tablename}""
                                )
                        )
                    ", token)
                    .ConfigureAwait(false);

                //If we have a prefix rule, apply it
                if (!string.IsNullOrWhiteSpace(prefixrule))
                    await cmd.SetCommandAndParameters($@"
                            DELETE FROM ""{tmpnames.Tablename}""
                            WHERE SUBSTR(""Path"", 1, LENGTH(@Rule)) != @Rule
                        ")
                        .SetParameterValue("@Rule", prefixrule)
                        .ExecuteNonQueryAsync(true, token)
                        .ConfigureAwait(false);

                // Then we recursively find the largest prefix
                var v0 = await cmd.ExecuteScalarAsync($@"
                        SELECT ""Path""
                        FROM ""{tmpnames.Tablename}""
                        ORDER BY LENGTH(""Path"") DESC
                        LIMIT 1
                    ", token)
                    .ConfigureAwait(false);

                var maxpath = "";
                if (v0 != null)
                    maxpath = v0.ToString() ?? "";

                var dirsep = Util.GuessDirSeparator(maxpath);

                var filecount = await cmd.ExecuteScalarInt64Async($@"
                        SELECT COUNT(*)
                        FROM ""{tmpnames.Tablename}""
                    ", 0, token)
                    .ConfigureAwait(false);

                var foundfiles = -1L;

                //TODO: Handle FS case-sensitive?
                await cmd.SetCommandAndParameters($@"
                        SELECT COUNT(*)
                        FROM ""{tmpnames.Tablename}""
                        WHERE SUBSTR(""Path"", 1, LENGTH(@Prefix)) = @Prefix
                    ")
                    .PrepareAsync(token)
                    .ConfigureAwait(false);

                while (filecount != foundfiles && maxpath.Length > 0)
                {
                    var mp = Util.AppendDirSeparator(maxpath, dirsep);
                    foundfiles = await cmd
                        .SetParameterValue("@Prefix", mp)
                        .ExecuteScalarInt64Async(0, token)
                        .ConfigureAwait(false);

                    if (filecount != foundfiles)
                    {
                        var oldlen = maxpath.Length;
                        var lix = maxpath.LastIndexOf(dirsep, maxpath.Length - 2, StringComparison.Ordinal);

                        maxpath = maxpath.Substring(0, lix + 1);
                        if (string.IsNullOrWhiteSpace(maxpath) || maxpath.Length == oldlen || maxpath == "\\\\")
                            maxpath = "";
                    }
                }

                // Special handling for Windows and multi-drive/UNC backups as they do not have a single common root
                if (string.IsNullOrWhiteSpace(maxpath) && string.IsNullOrWhiteSpace(prefixrule))
                {
                    // Read the paths before looking into each root: each look drops a temporary
                    // table when it is done, and that waits for the command timeout while a
                    // reader is still open on the connection
                    var paths = await cmd.ExecuteReaderEnumerableAsync($@"
                            SELECT ""Path""
                            FROM ""{tmpnames.Tablename}""
                        ", token)
                        .Select(x => x.ConvertValueToString(0) ?? "")
                        .ToListAsync(token)
                        .ConfigureAwait(false);

                    var roots = paths
                        .Select(x => x.Substring(0, 1))
                        .Distinct()
                        .Where(x => x != "\\");

                    //unc path like \\server.domain\
                    var regexUNCPrefix = new System.Text.RegularExpressions.Regex(@"^\\\\.*?\\");
                    var rootsUNC = paths
                        .Select(x => regexUNCPrefix.Match(x))
                        .Where(x => x.Success)
                        .Select(x => x.Value)
                        .Distinct();

                    foreach (var root in roots.Concat(rootsUNC))
                        yield return await GetLargestPrefixAsync(filter, root, token)
                            .FirstAsync(token)
                            .ConfigureAwait(false);

                    // Each root has been returned, and there is no common prefix to add to them
                    yield break;
                }

                yield return new FileversionFixed
                {
                    Path = maxpath == "" ? "" : Util.AppendDirSeparator(maxpath, dirsep)
                };
            }

            /// <summary>
            /// Asynchronously retrieves all folder entries from the specified table that match the given prefix.
            /// </summary>
            /// <param name="cmd">The SqliteCommand to execute.</param>
            /// <param name="prefix">The prefix to filter folder entries by.</param>
            /// <param name="table">The name of the table to query.</param>
            /// <param name="token"> A cancellation token to cancel the operation.</param>
            /// <returns>An asynchronous enumerable of folder entries.</returns>
            private static async IAsyncEnumerable<string> SelectFolderEntriesAsync(SqliteCommand cmd, string prefix, string table, [EnumeratorCancellation] CancellationToken token)
            {
                if (!string.IsNullOrEmpty(prefix))
                    prefix = Util.AppendDirSeparator(prefix, Util.GuessDirSeparator(prefix));

                var ppl = prefix.Length;
                cmd.SetCommandAndParameters($@"
                    SELECT DISTINCT ""Path""
                    FROM ""{table}""
                ");
                await using var rd = await cmd.ExecuteReaderAsync(writeLog: false, token).ConfigureAwait(false);
                while (await rd.ReadAsync(token).ConfigureAwait(false))
                {
                    var s = rd.ConvertValueToString(0) ?? "";
                    if (!s.StartsWith(prefix, StringComparison.Ordinal))
                        continue;

                    var dirsep = Util.GuessDirSeparator(s);

                    s = s.Substring(ppl);
                    var ix = s.IndexOf(dirsep, StringComparison.Ordinal);
                    if (ix > 0 && ix != s.Length - 1)
                        s = s.Substring(0, ix + 1);

                    yield return prefix + s;
                }
            }

            /// <summary>
            /// Creates a temporary table with the size of each of the given paths in each of the selected filesets,
            /// indexed by path and fileset. Folders and paths that are not in a fileset have no row.
            /// </summary>
            /// <remarks>
            /// The path of a file is built from its prefix and name, so a join on it cannot use an index.
            /// Joining the listed paths with these sizes as a subquery read all the files of a fileset for each listed path.
            /// </remarks>
            /// <param name="cmd">The command to use.</param>
            /// <param name="pathTable">The table with the paths to look up, in a column named Path.</param>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>A task that when awaited contains the name of the new table.</returns>
            private async Task<string> CreateFileSizesTableAsync(SqliteCommand cmd, string pathTable, CancellationToken token)
            {
                var name = $"FileSizes-{Library.Utility.Utility.GetHexGuid()}";
                await cmd.ExecuteNonQueryAsync($@"
                        CREATE TEMPORARY TABLE ""{name}"" AS
                        SELECT
                            ""Blockset"".""Length"" AS ""Length"",
                            ""FilesetEntry"".""FilesetID"" AS ""FilesetID"",
                            ""File"".""Path"" AS ""Path""
                        FROM
                            ""Blockset"",
                            ""FilesetEntry"",
                            ""File""
                        WHERE
                            ""File"".""BlocksetID"" = ""Blockset"".""ID""
                            AND ""FilesetEntry"".""FileID"" = ""File"".""ID""
                            AND ""FilesetEntry"".""FilesetID"" IN (
                                SELECT DISTINCT ""FilesetID""
                                FROM ""{m_tablename}""
                            )
                            AND ""File"".""Path"" IN (
                                SELECT ""Path""
                                FROM ""{pathTable}""
                            )
                    ", token)
                    .ConfigureAwait(false);

                await cmd.ExecuteNonQueryAsync($@"
                        CREATE INDEX ""{name}_PathFilesetIndex""
                        ON ""{name}"" (
                            ""Path"",
                            ""FilesetID""
                        )
                    ", token)
                    .ConfigureAwait(false);

                return name;
            }

            /// <summary>
            /// Drops a temporary table, ignoring errors.
            /// </summary>
            /// <param name="name">The name of the table, or <c>null</c> if it was not created.</param>
            /// <param name="token">A cancellation token to cancel the operation.</param>
            /// <returns>A task that completes when the table is dropped.</returns>
            private async Task DropTableAsync(string? name, CancellationToken token)
            {
                if (name == null)
                    return;

                try
                {
                    await using var c = m_db.Connection.CreateCommand();
                    await c.ExecuteNonQueryAsync($@"DROP TABLE IF EXISTS ""{name}""", token)
                        .ConfigureAwait(false);
                }
                catch
                {
                }
            }

            /// <inheritdoc />
            public async IAsyncEnumerable<IFileversion> SelectFolderContentsAsync(IFilter filter, [EnumeratorCancellation] CancellationToken token)
            {
                var tbname = $"Filenames-{Library.Utility.Utility.GetHexGuid()}";
                string? sizesTable = null;
                try
                {
                    string pathprefix;
                    if (filter == null || filter.Empty)
                        pathprefix = "";
                    else if (filter as FilterExpression == null
                            || ((FilterExpression)filter).Type != FilterType.Simple
                            || ((FilterExpression)filter).GetSimpleList().Length != 1)
                        throw new ArgumentException("Filter for list-folder-contents must be a path prefix with no wildcards", nameof(filter));
                    else
                        pathprefix = ((FilterExpression)filter).GetSimpleList().First();

                    var dirsep = Util.GuessDirSeparator(pathprefix);

                    if (pathprefix.Length > 0 || dirsep == "/")
                        pathprefix = Util.AppendDirSeparator(pathprefix, dirsep);

                    await using var tmpnames = await FilteredFilenameTable
                        .CreateFilteredFilenameTableAsync(m_db, new FilterExpression(pathprefix + "*", true), token)
                        .ConfigureAwait(false);
                    await using var cmd = m_db.Connection.CreateCommand();
                    //First we trim the filelist to exclude filenames not found in any of the filesets
                    await cmd.ExecuteNonQueryAsync($@"
                            DELETE FROM ""{tmpnames.Tablename}""
                            WHERE ""Path"" NOT IN (
                                SELECT DISTINCT ""Path""
                                FROM
                                    ""File"",
                                    ""FilesetEntry""
                                WHERE
                                    ""FilesetEntry"".""FileID"" = ""File"".""ID""
                                    AND ""FilesetEntry"".""FilesetID"" IN (
                                        SELECT ""FilesetID""
                                        FROM ""{m_tablename}""
                                    )
                            )
                        ", token)
                        .ConfigureAwait(false);

                    // If we had instr support this would work:
                    /*var distinctPaths = @"SELECT DISTINCT :1 || " +
                        @"CASE(INSTR(SUBSTR(""Path"", :2), '/')) " +
                        @"WHEN 0 THEN SUBSTR(""Path"", :2) " +
                        @"ELSE SUBSTR(""Path"", :2,  INSTR(SUBSTR(path, :2), '/')) " +
                        @"END AS ""Path"", ""FilesetID"" " +
                        @" FROM (" + cartesianPathFileset + @")";*/

                    // Instead we manually iterate the paths
                    await cmd.ExecuteNonQueryAsync($@"
                            CREATE TEMPORARY TABLE ""{tbname}"" (
                                ""Path"" TEXT NOT NULL
                            )
                        ", token)
                        .ConfigureAwait(false);

                    await using (var c2 = m_db.Connection.CreateCommand())
                    {
                        c2.SetCommandAndParameters($@"
                                INSERT INTO ""{tbname}"" (""Path"")
                                VALUES (@Path)
                            ");

                        using (new Logging.Timer(LOGTAG, "ListFolderContents", "Inserting paths into table"))
                            await foreach (var n in SelectFolderEntriesAsync(cmd, pathprefix, tmpnames.Tablename, token).Distinct().ConfigureAwait(false))
                                await c2
                                    .SetParameterValue("@Path", n)
                                    .ExecuteNonQueryAsync(writeLog: false, token) // Not logging as we log the total time
                                    .ConfigureAwait(false);

                        await c2.ExecuteNonQueryAsync($@"
                                CREATE INDEX ""{tbname}_PathIndex""
                                ON ""{tbname}"" (""Path"")
                            ", token)
                            .ConfigureAwait(false);
                    }

                    //Then we select the matching results
                    var filesets = $@"
                            SELECT
                                ""FilesetID"",
                                ""Timestamp""
                            FROM ""{m_tablename}""
                            ORDER BY ""Timestamp"" DESC
                        ";

                    var cartesianPathFileset = $@"
                            SELECT
                                ""A"".""Path"",
                                ""B"".""FilesetID"",
                                ""B"".""Timestamp""
                            FROM
                                ""{tbname}"" ""A"",
                                ({filesets}) ""B""
                            ORDER BY
                                ""A"".""Path"" ASC,
                                ""B"".""Timestamp"" DESC
                        ";

                    sizesTable = await CreateFileSizesTableAsync(cmd, tbname, token)
                        .ConfigureAwait(false);

                    var query = @$"
                            SELECT
                                ""C"".""Path"",
                                ""D"".""Length"",
                                ""C"".""FilesetID""
                            FROM ({cartesianPathFileset}) ""C""
                            LEFT OUTER JOIN ""{sizesTable}"" ""D""
                                ON ""C"".""FilesetID"" = ""D"".""FilesetID""
                                AND ""C"".""Path"" = ""D"".""Path""
                            ORDER BY
                                ""C"".""Path"" ASC,
                                ""C"".""Timestamp"" DESC
                        ";

                    await using var rd = await cmd
                        .ExecuteReaderAsync(query, token)
                        .ConfigureAwait(false);

                    if (await rd.ReadAsync(token).ConfigureAwait(false))
                    {
                        bool more;
                        do
                        {
                            var f = new Fileversion(rd);
                            if (!(string.IsNullOrWhiteSpace(f.Path) || f.Path == pathprefix))
                            {
                                yield return f;
                                more = f.More;
                            }
                            else
                            {
                                more = await rd.ReadAsync(token)
                                    .ConfigureAwait(false);
                            }

                        } while (more);
                    }
                }
                finally
                {
                    await DropTableAsync(sizesTable, token).ConfigureAwait(false);
                    await DropTableAsync(tbname, token).ConfigureAwait(false);
                }
            }

            /// <inheritdoc />
            public async IAsyncEnumerable<IFileversion> SelectFilesAsync(IFilter filter, [EnumeratorCancellation] CancellationToken token)
            {
                await using var tmpnames = await FilteredFilenameTable
                    .CreateFilteredFilenameTableAsync(m_db, filter, token)
                    .ConfigureAwait(false);
                await using var cmd = m_db.Connection.CreateCommand();
                //First we trim the filelist to exclude filenames not found in any of the filesets
                await cmd.ExecuteNonQueryAsync($@"
                        DELETE FROM ""{tmpnames.Tablename}""
                        WHERE ""Path"" NOT IN (
                            SELECT DISTINCT ""Path""
                            FROM
                                ""File"",
                                ""FilesetEntry""
                            WHERE
                                ""FilesetEntry"".""FileID"" = ""File"".""ID""
                                AND ""FilesetEntry"".""FilesetID"" IN (
                                    SELECT ""FilesetID""
                                    FROM ""{m_tablename}""
                                )
                        )
                    ", token)
                    .ConfigureAwait(false);

                //Then we select the matching results
                var filesets = $@"
                        SELECT
                            ""FilesetID"",
                            ""Timestamp""
                        FROM ""{m_tablename}""
                        ORDER BY ""Timestamp"" DESC
                    ";

                var cartesianPathFileset = $@"
                        SELECT
                            ""A"".""Path"",
                            ""B"".""FilesetID"",
                            ""B"".""Timestamp""
                        FROM
                            ""{tmpnames.Tablename}"" ""A"",
                            ({filesets}) ""B""
                        ORDER BY
                            ""A"".""Path"" ASC,
                            ""B"".""Timestamp"" DESC
                    ";

                string? sizesTable = null;
                try
                {
                    sizesTable = await CreateFileSizesTableAsync(cmd, tmpnames.Tablename, token)
                        .ConfigureAwait(false);

                    var query = @$"
                            SELECT
                                ""C"".""Path"",
                                ""D"".""Length"",
                                ""C"".""FilesetID""
                            FROM ({cartesianPathFileset}) ""C""
                            LEFT OUTER JOIN ""{sizesTable}"" ""D""
                                ON ""C"".""FilesetID"" = ""D"".""FilesetID""
                                AND ""C"".""Path"" = ""D"".""Path""
                            ORDER BY
                                ""C"".""Path"" ASC,
                                ""C"".""Timestamp"" DESC
                        ";

                    await using var rd = await cmd.ExecuteReaderAsync(query, token)
                        .ConfigureAwait(false);
                    if (await rd.ReadAsync(token).ConfigureAwait(false))
                    {
                        bool more;
                        do
                        {
                            var f = new Fileversion(rd);
                            yield return f;
                            more = f.More;
                        } while (more);
                    }
                }
                finally
                {
                    await DropTableAsync(sizesTable, token).ConfigureAwait(false);
                }
            }

            /// <inheritdoc />
            public async Task TakeFirstAsync(CancellationToken token)
            {
                await using var cmd = m_db.Connection.CreateCommand();
                await cmd.ExecuteNonQueryAsync($@"
                    DELETE FROM ""{m_tablename}""
                    WHERE ""FilesetID"" NOT IN (
                        SELECT ""FilesetID""
                        FROM ""{m_tablename}""
                        ORDER BY ""Timestamp"" DESC
                        LIMIT 1
                    )
                ", token)
                    .ConfigureAwait(false);
            }

            /// <inheritdoc />
            public async IAsyncEnumerable<IFileset> QuickSetsAsync([EnumeratorCancellation] CancellationToken token)
            {
                var dict = new Dictionary<long, long>();
                for (var i = 0; i < m_filesets.Length; i++)
                    dict[m_filesets[i].Key] = i;

                await using var cmd = m_db.Connection.CreateCommand();
                await using var rd = await cmd.ExecuteReaderAsync(@"
                    SELECT DISTINCT
                        ""ID"",
                        ""IsFullBackup"",
                        ""Label"",
                        ""SkippedPaths"",
                        ""IncompletePaths""
                    FROM ""Fileset""
                    ORDER BY ""Timestamp"" DESC
                ", token)
                    .ConfigureAwait(false);
                while (await rd.ReadAsync(token).ConfigureAwait(false))
                {
                    var id = rd.ConvertValueToInt64(0);
                    var backupType = rd.GetInt32(1);
                    var label = rd.ConvertValueToString(2);
                    var e = dict[id];

                    yield return new Fileset(
                        e,
                        backupType,
                        m_filesets[e].Value,
                        -1L,
                        -1L,
                        label,
                        rd.IsDBNull(3) ? null : rd.GetInt64(3),
                        rd.IsDBNull(4) ? null : rd.GetInt64(4)
                    );
                }
            }

            /// <inheritdoc />
            public async IAsyncEnumerable<IFileset> SetsAsync([EnumeratorCancellation] CancellationToken token)
            {
                var dict = new Dictionary<long, long>();
                for (var i = 0; i < m_filesets.Length; i++)
                    dict[m_filesets[i].Key] = i;

                var summation = $@"
                    SELECT
                        ""A"".""FilesetID"" AS ""FilesetID"",
                        COUNT(*) AS ""FileCount"",
                        SUM(""C"".""Length"") AS ""FileSizes""
                    FROM
                        ""FilesetEntry"" ""A"",
                        ""File"" ""B"",
                        ""Blockset"" ""C""
                    WHERE
                        ""A"".""FileID"" = ""B"".""ID""
                        AND ""B"".""BlocksetID"" = ""C"".""ID""
                        AND ""A"".""FilesetID"" IN (
                            SELECT DISTINCT ""FilesetID""
                            FROM ""{m_tablename}"")
                            GROUP BY ""A"".""FilesetID""
                ";

                await using var cmd = m_db.Connection.CreateCommand(m_db.Transaction);
                await using var rd = await cmd.ExecuteReaderAsync($@"
                    SELECT DISTINCT
                        ""A"".""FilesetID"",
                        ""A"".""IsFullBackup"",
                        ""B"".""FileCount"",
                        ""B"".""FileSizes"",
                        ""A"".""Label"",
                        ""A"".""SkippedPaths"",
                        ""A"".""IncompletePaths""
                    FROM ""{m_tablename}"" ""A""
                    LEFT OUTER JOIN ( {summation} ) ""B""
                        ON ""A"".""FilesetID"" = ""B"".""FilesetID""
                    ORDER BY ""A"".""Timestamp"" DESC
                ", token)
                    .ConfigureAwait(false);

                while (await rd.ReadAsync(token).ConfigureAwait(false))
                {
                    var id = rd.ConvertValueToInt64(0);
                    var isFullBackup = rd.GetInt32(1);
                    var e = dict[id];
                    var filecount = rd.ConvertValueToInt64(2, -1L);
                    var filesizes = rd.ConvertValueToInt64(3, -1L);
                    var label = rd.ConvertValueToString(4);

                    yield return new Fileset(
                        e,
                        isFullBackup,
                        m_filesets[e].Value,
                        filecount,
                        filesizes,
                        label,
                        rd.IsDBNull(5) ? null : rd.GetInt64(5),
                        rd.IsDBNull(6) ? null : rd.GetInt64(6)
                    );
                }
            }

            public void Dispose()
            {
                DisposeAsync().AsTask().Await();
            }

            public async ValueTask DisposeAsync()
            {
                if (m_tablename != null)
                {
                    try
                    {
                        await using var cmd = m_db.Connection.CreateCommand();
                        await cmd
                            .ExecuteNonQueryAsync(@$"DROP TABLE IF EXISTS ""{m_tablename}"" ", default)
                            .ConfigureAwait(false);
                    }
                    catch { }
                    finally { m_tablename = null!; }
                }
            }
        }

        /// <summary>
        /// Creates a new instance of <see cref="FileSets"/> with the specified time and versions.
        /// </summary>
        /// <param name="time">The time to filter filesets by.</param>
        /// <param name="versions">An array of versions to filter filesets by.</param>
        /// <returns>A task that when awaited returns a new instance of <see cref="FileSets"/>.</returns>
        public async Task<IFileSets> SelectFileSetsAsync(DateTime time, long[] versions, CancellationToken token)
        {
            return await FileSets.CreateAsync(this, time, versions, token)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Represents a fileset entry in the list fileset results.
        /// </summary>
        /// <param name="Version">The fileset version.</param>
        /// <param name="ID">The fileset ID</param>
        /// <param name="IsFullBackup">Flag indicating if the backup is a full backup or synthetic backup.</param>
        /// <param name="Time">The timestamp of the fileset.</param>
        /// <param name="FileCount">The number of files in the fileset.</param>
        /// <param name="FileSizes">>The total size of files in the fileset.</param>
        /// <param name="Label">The label assigned to the fileset, if any.</param>
        /// <param name="SkippedPaths">The number of source paths left out of the fileset, if recorded.</param>
        /// <param name="IncompletePaths">The number of source paths in the fileset that had a problem, if recorded.</param>
        private sealed record FilesetEntry(long Version, long ID, bool? IsFullBackup, DateTime Time, long? FileCount, long? FileSizes, string? Label, long? SkippedPaths, long? IncompletePaths) : IListFilesetResultFileset;

        /// <summary>
        /// Lists all filesets with summary data.
        /// </summary>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>An asynchronous enumerable of fileset entries.</returns>
        public async IAsyncEnumerable<IListFilesetResultFileset> ListFilesetsExtendedAsync([EnumeratorCancellation] CancellationToken token)
        {
            const string query = @"
                SELECT
                    ""f"".""ID"" AS ""FilesetID"",
                    ""f"".""Timestamp"",
                    ""f"".""IsFullBackup"",
                    COUNT(""b"".""ID"") AS ""NumberOfFiles"",
                    COALESCE(SUM(""b"".""Length""), 0) AS ""TotalFileSize"",
                    ""f"".""Label"",
                    ""f"".""SkippedPaths"",
                    ""f"".""IncompletePaths""
                FROM ""Fileset"" ""f""
                LEFT JOIN ""FilesetEntry"" ""fe""
                    ON ""f"".""ID"" = ""fe"".""FilesetID""
                LEFT JOIN ""FileLookup"" ""fl""
                    ON ""fe"".""FileID"" = ""fl"".""ID""
                LEFT JOIN ""Blockset"" ""b""
                    ON ""fl"".""BlocksetID"" = ""b"".""ID""
                GROUP BY ""f"".""ID""
                ORDER BY ""f"".""Timestamp"" DESC;
            ";

            var version = 0L;
            await using var cmd = m_connection.CreateCommand(query);
            await foreach (var rd in cmd.ExecuteReaderEnumerableAsync(token).ConfigureAwait(false))
            {
                var id = rd.ConvertValueToInt64(0);
                var time = ParseFromEpochSeconds(rd.ConvertValueToInt64(1));
                var isFullBackup = rd.GetInt32(2) == BackupType.FULL_BACKUP;
                var filecount = rd.ConvertValueToInt64(3, -1L);
                var filesizes = rd.ConvertValueToInt64(4, -1L);
                var label = rd.ConvertValueToString(5);
                long? skippedPaths = rd.IsDBNull(6) ? null : rd.ConvertValueToInt64(6);
                long? incompletePaths = rd.IsDBNull(7) ? null : rd.ConvertValueToInt64(7);

                yield return new FilesetEntry(
                    version++, id,
                    isFullBackup,
                    time,
                    filecount,
                    filesizes,
                    label,
                    skippedPaths,
                    incompletePaths
                );
            }
        }

        /// <summary>
        /// Represents a folder entry in the list folder results.
        /// </summary>
        /// <param name="FileId">The FilesetEntry ID.</param>
        /// <param name="Path">The path of the folder entry.</param>
        /// <param name="Size">The size of the folder entry.</param>
        /// <param name="IsDirectory">Indicates if the entry is a directory.</param>
        /// <param name="IsSymlink">Indicates if the entry is a symbolic link.</param>
        /// <param name="LastModified">The last modified date of the folder entry.</param>
        /// <param name="Metadata">The metadata of the folder entry, if any.</param>
        public sealed record FolderEntry(long FileId, string Path, long Size, bool IsDirectory, bool IsSymlink, DateTime LastModified, Dictionary<string, string?>? Metadata) : IListFolderEntry;

        /// <summary>
        /// Gets the number of pages for a paginated result.
        /// </summary>
        /// <param name="totalCount">The total number of results, or -1 when it is not counted.</param>
        /// <param name="limit">The page size, which can be long.MaxValue.</param>
        /// <returns>The number of pages, or -1 when the total is not counted.</returns>
        private static int GetTotalPages(long totalCount, long limit)
            // The count is not rounded up by adding the limit to it, as that overflows for long.MaxValue
            => totalCount < 0 ? -1
                : totalCount == 0 ? 0
                : (int)Math.Min((totalCount - 1) / limit + 1, int.MaxValue);

        /// <summary>
        /// Lists the folder entries for a given fileset and prefix IDs.
        /// </summary>
        /// <param name="prefixIds">The prefix IDs to filter the folder entries.</param>
        /// <param name="filesetid">The fileset ID to filter the folder entries.</param>
        /// <param name="offset">The offset for pagination.</param>
        /// <param name="limit">>The limit for pagination.</param>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited returns a paginated result set of folder entries.</returns>
        public async Task<IPaginatedResults<IListFolderEntry>> ListFolderAsync(IEnumerable<long> prefixIds, long filesetid, long offset, long limit, CancellationToken token)
        {
            if (offset != 0 && limit <= 0)
                throw new ArgumentException("Cannot use offset without limit specified.", nameof(offset));
            if (limit <= 0)
                limit = long.MaxValue;

            var prefixIdsList = prefixIds.ToList();
            if (prefixIdsList.Count == 0)
                return new PaginatedResults<IListFolderEntry>(0, (int)limit, 0, 0, Enumerable.Empty<IListFolderEntry>());

            await using var prefixIdsTable = await TemporaryDbValueList.CreateAsync(this, prefixIdsList, token)
                .ConfigureAwait(false);

            await using var cmd = m_connection.CreateCommand();

            // Then query the matching files
            cmd.SetCommandAndParameters($@"
                SELECT
                    ""fe"".""FileID"",
                    ""pp"".""Prefix"" || ""fl"".""Path"" AS ""FullPath"",
                    ""b"".""Length"",
                    (CASE
                        WHEN ""fl"".""BlocksetID"" = @FolderBlocksetId
                        THEN 1
                        ELSE 0
                    END) AS ""IsDirectory"",
                    (CASE
                        WHEN ""fl"".""BlocksetID"" = @SymlinkBlocksetId
                        THEN 1
                        ELSE 0
                    END) AS ""IsSymlink"",
                    ""fe"".""Lastmodified""
                FROM ""FilesetEntry"" ""fe""
                INNER JOIN ""FileLookup"" ""fl""
                    ON ""fe"".""FileID"" = ""fl"".""ID""
                INNER JOIN ""PathPrefix"" ""pp""
                    ON ""fl"".""PrefixID"" = ""pp"".""ID""
                LEFT JOIN ""Blockset"" ""b""
                    ON ""fl"".""BlocksetID"" = ""b"".""ID""
                WHERE
                    ""fe"".""FilesetID"" = @filesetid
                    AND ""fl"".""PrefixID"" IN (@PrefixIds)
                ORDER BY
                    ""pp"".""Prefix"" ASC,
                    ""fl"".""Path"" ASC
                LIMIT @limit
                OFFSET @offset
            ")
                .SetParameterValue("@FolderBlocksetId", FOLDER_BLOCKSET_ID)
                .SetParameterValue("@SymlinkBlocksetId", SYMLINK_BLOCKSET_ID)
                .SetParameterValue("@filesetid", filesetid)
                .SetParameterValue("@limit", limit)
                .SetParameterValue("@offset", offset);

            await cmd.ExpandInClauseParameterMssqliteAsync("@PrefixIds", prefixIdsTable, token)
                .ConfigureAwait(false);

            var results = new List<IListFolderEntry>();
            await foreach (var rd in cmd.ExecuteReaderEnumerableAsync(token).ConfigureAwait(false))
            {
                var id = rd.ConvertValueToInt64(0);
                var path = rd.ConvertValueToString(1) ?? string.Empty;
                var size = rd.ConvertValueToInt64(2);
                var isDir = rd.GetInt32(3) != 0;
                var isSymlink = rd.GetInt32(4) != 0;
                var lastModified = new DateTime(rd.ConvertValueToInt64(5, 0), DateTimeKind.Utc);

                results.Add(new FolderEntry(
                    id,
                    path,
                    size,
                    isDir,
                    isSymlink,
                    lastModified,
                    null
                ));
            }

            long totalCount;
            if (offset != 0)
            {
                // Only calculate the total for the first query
                totalCount = -1;
            }
            else if (results.Count < limit)
            {
                // A page that is not full holds all the results, so we already know the total.
                // A full page may have more results after it, so those are counted below
                totalCount = results.Count;
            }
            else
            {
                // Get the total count of files for the given fileset and prefix IDs
                cmd.SetCommandAndParameters($@"
                    SELECT COUNT(*)
                    FROM ""FilesetEntry"" ""fe""
                    INNER JOIN ""FileLookup"" ""fl""
                        ON ""fe"".""FileID"" = ""fl"".""ID""
                    WHERE
                        ""fe"".""FilesetID"" = @filesetid
                        AND ""fl"".""PrefixID"" IN (@PrefixIds)
                ")
                    .SetParameterValue("@filesetid", filesetid);

                await cmd.ExpandInClauseParameterMssqliteAsync("@PrefixIds", prefixIdsTable, token)
                    .ConfigureAwait(false);

                totalCount = await cmd.ExecuteScalarInt64Async(0, token)
                    .ConfigureAwait(false);
            }

            // Return paginated results
            var intLimit = limit > int.MaxValue ? int.MaxValue : (int)limit;
            return new PaginatedResults<IListFolderEntry>((int)(offset / limit), (int)intLimit, GetTotalPages(totalCount, limit), totalCount, results);
        }


        /// <summary>
        /// Gets the prefix IDs for a given set of folder-prefixes.
        /// </summary>
        /// <param name="prefixes">The prefixes to get the IDs for.</param>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>An asynchronous enumerable of prefix IDs.</returns>
        public async IAsyncEnumerable<long> GetPrefixIdsAsync(IEnumerable<string> prefixes, [EnumeratorCancellation] CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand();
            await using var prefixesTable = await TemporaryDbValueList.CreateAsync(this, prefixes, token)
                .ConfigureAwait(false);

            // Map folders to prefix IDs
            cmd.SetCommandAndParameters($@"
                SELECT ""ID""
                FROM ""PathPrefix""
                WHERE ""Prefix"" IN (@Prefixes)
            ");

            await cmd.ExpandInClauseParameterMssqliteAsync("@Prefixes", prefixesTable, token)
                .ConfigureAwait(false);

            await foreach (var rd in cmd.ExecuteReaderEnumerableAsync(token).ConfigureAwait(false))
                yield return rd.ConvertValueToInt64(0);
        }

        /// <summary>
        /// Gets the minimal unique prefix entries for a given fileset ID.
        /// This returns the roots of all unique paths in the fileset.
        /// </summary>
        /// <param name="filesetId">The fileset id.</param>
        /// <param name="token"> A cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited returns a list of the entries that are unique roots.</returns>
        public async IAsyncEnumerable<IListFolderEntry> GetMinimalUniquePrefixEntriesAsync(long filesetId, [EnumeratorCancellation] CancellationToken token)
        {
            await using var cmd = m_connection.CreateCommand();
            cmd.SetCommandAndParameters(@"
                SELECT
                    fe.""FileID"",
                    pp.""Prefix"" || fl.""Path"" AS ""FullPath"",
                    b.""Length"",
                    CASE WHEN fl.""BlocksetID"" = -100 THEN 1 ELSE 0 END AS ""IsDirectory"",
                    CASE WHEN fl.""BlocksetID"" = -200 THEN 1 ELSE 0 END AS ""IsSymlink"",
                    fe.""Lastmodified""
                FROM ""FilesetEntry"" fe
                JOIN ""FileLookup"" fl ON fe.""FileID"" = fl.""ID""
                JOIN ""PathPrefix"" pp ON fl.""PrefixID"" = pp.""ID""
                LEFT JOIN ""Blockset"" b ON fl.""BlocksetID"" = b.""ID""
                WHERE fe.""FilesetID"" = @FilesetId
                ORDER BY ""FullPath"";
            ")
                .SetTransaction(m_rtr)
                .SetParameterValue("@FilesetId", filesetId);

            string? lastRoot = null;
            var lastRootIsFolder = false;

            await foreach (var rd in cmd.ExecuteReaderEnumerableAsync(token))
            {
                var path = rd.ConvertValueToString(1) ?? string.Empty;
                // A folder root ends with a directory separator, and every entry below it starts
                // with that prefix. A file root has nothing below it, so an entry that merely
                // continues its name (notes.txt.old after notes.txt) is a root of its own.
                if (lastRoot == null || !lastRootIsFolder || !path.StartsWith(lastRoot, StringComparison.Ordinal))
                {
                    lastRoot = path;
                    lastRootIsFolder = path.EndsWith('/') || path.EndsWith('\\');
                    var id = rd.ConvertValueToInt64(0);
                    var size = rd.ConvertValueToInt64(2, -1);
                    var isDir = rd.GetInt32(3) != 0;
                    var isSymlink = rd.GetInt32(4) != 0;
                    var lastModified = new DateTime(rd.ConvertValueToInt64(5, 0), DateTimeKind.Utc);

                    yield return new FolderEntry(id, path, size, isDir, isSymlink, lastModified, null);
                }
            }
        }

        /// <summary>
        /// Extends folder entries with additional metadata from the Metadataset table.
        /// Note that this modifies the input entries in-place.
        /// </summary>
        /// <param name="filesetIds">The file IDs to fetch metadata for.</param>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited returns the extended folder entries.</returns>
        public async Task<Dictionary<long, Dictionary<string, string?>>> GetMetadataForFilesetIdsAsync(IEnumerable<long> filesetIds, CancellationToken token)
        {
            await using var filesetIdsTable = await TemporaryDbValueList.CreateAsync(this, filesetIds, token)
                .ConfigureAwait(false);

            await using var cmd = m_connection.CreateCommand();
            cmd.SetCommandAndParameters(@"
                SELECT
                    fe.""FileID"",
                    md.""Content""
                FROM ""FilesetEntry"" fe
                INNER JOIN ""FileLookup"" fl
                    ON fe.""FileID"" = fl.""ID""
                INNER JOIN ""Metadataset"" md
                    ON fl.""MetadataID"" = md.""ID""
                
                WHERE md.""Content"" IS NOT NULL
                AND fe.""FileID"" IN (@Ids)
            ")
                .SetTransaction(m_rtr);

            await cmd
                .ExpandInClauseParameterMssqliteAsync("@Ids", filesetIdsTable, token)
                .ConfigureAwait(false);

            var map = new Dictionary<long, Dictionary<string, string?>>();
            await foreach (var rd in cmd.ExecuteReaderEnumerableAsync(token))
            {
                var id = rd.ConvertValueToInt64(0);
                var metadata = rd.ConvertValueToString(1);
                if (string.IsNullOrWhiteSpace(metadata))
                    continue;

                try
                {
                    var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string?>>(metadata);
                    if (dict == null)
                        continue;

                    map[id] = dict;
                }
                catch (Exception ex)
                {
                    Log.WriteWarningMessage(LOGTAG, "InvalidMetadata", ex, $"Failed to parse metadata for FileID {id}");
                }
            }

            return map;
        }

        /// <summary>
        /// Gets the metadata for specific paths, optionally restricted to some filesets.
        /// If a path has different metadata in the filesets, the newest is returned.
        /// </summary>
        /// <param name="paths">Full paths to match exactly; a folder is stored with a trailing directory separator.</param>
        /// <param name="filesetIds">Optional fileset IDs to restrict the lookup to.</param>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited returns the metadata for the paths that have any, keyed by path.</returns>
        public async Task<Dictionary<string, Dictionary<string, string?>>> GetMetadataForPathsAsync(IEnumerable<string> paths, long[]? filesetIds, CancellationToken token)
        {
            var map = new Dictionary<string, Dictionary<string, string?>>();
            var pathList = (paths ?? []).Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList();
            if (pathList.Count == 0)
                return map;

            // A path is stored split into a prefix and a name (PathPrefix.Prefix || FileLookup.Path),
            // so match on the joined value. The prefix ids narrow the lookup to the index on FileLookup.
            var prefixIds = await GetPrefixIdsAsync(pathList.Select(x => SplitIntoPrefixAndName(x).Key).Distinct(), token)
                .ToListAsync(token)
                .ConfigureAwait(false);
            if (prefixIds.Count == 0)
                return map;

            await using var filesetIdTable = filesetIds != null && filesetIds.Length > 0
                ? await TemporaryDbValueList.CreateAsync(this, filesetIds, token).ConfigureAwait(false)
                : null;
            await using var pathsTable = await TemporaryDbValueList.CreateAsync(this, pathList, token)
                .ConfigureAwait(false);
            await using var prefixIdsTable = await TemporaryDbValueList.CreateAsync(this, prefixIds, token)
                .ConfigureAwait(false);

            await using var cmd = m_connection.CreateCommand();
            cmd.SetCommandAndParameters(@$"
                SELECT
                    ""pp"".""Prefix"" || ""fl"".""Path"" AS ""FullPath"",
                    ""md"".""Content""
                FROM ""FilesetEntry"" ""fe""
                INNER JOIN ""FileLookup"" ""fl""
                    ON ""fe"".""FileID"" = ""fl"".""ID""
                INNER JOIN ""PathPrefix"" ""pp""
                    ON ""fl"".""PrefixID"" = ""pp"".""ID""
                INNER JOIN ""Fileset"" ""f""
                    ON ""fe"".""FilesetID"" = ""f"".""ID""
                INNER JOIN ""Metadataset"" ""md""
                    ON ""fl"".""MetadataID"" = ""md"".""ID""
                WHERE ""md"".""Content"" IS NOT NULL
                    AND ""fl"".""PrefixID"" IN (@PrefixIds)
                    AND (""pp"".""Prefix"" || ""fl"".""Path"") IN (@Paths)
                    {(filesetIdTable != null ? @"AND ""fe"".""FilesetID"" IN (@FilesetIds)" : "")}
                ORDER BY ""f"".""Timestamp"" ASC
            ")
                .SetTransaction(m_rtr);

            await cmd.ExpandInClauseParameterMssqliteAsync("@PrefixIds", prefixIdsTable, token)
                .ConfigureAwait(false);
            await cmd.ExpandInClauseParameterMssqliteAsync("@Paths", pathsTable, token)
                .ConfigureAwait(false);
            if (filesetIdTable != null)
                await cmd.ExpandInClauseParameterMssqliteAsync("@FilesetIds", filesetIdTable, token)
                    .ConfigureAwait(false);

            await foreach (var rd in cmd.ExecuteReaderEnumerableAsync(token).ConfigureAwait(false))
            {
                var path = rd.ConvertValueToString(0);
                var metadata = rd.ConvertValueToString(1);
                if (string.IsNullOrEmpty(path) || string.IsNullOrWhiteSpace(metadata))
                    continue;

                try
                {
                    var dict = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string?>>(metadata);
                    if (dict != null)
                        // The rows are ordered oldest first, so the newest fileset wins
                        map[path] = dict;
                }
                catch (Exception ex)
                {
                    Log.WriteWarningMessage(LOGTAG, "InvalidMetadata", ex, $"Failed to parse metadata for path {path}");
                }
            }

            return map;
        }

        /// <summary>
        /// Lists all versions of specific file paths, optionally filtered by fileset IDs.
        /// </summary>
        /// <param name="paths">Full paths to match exactly; a folder is stored with a trailing directory separator.</param>
        /// <param name="filesetIds">Optional fileset IDs to restrict the search to.</param>
        /// <param name="offset">Pagination offset.</param>
        /// <param name="limit">Pagination limit.</param>
        /// <param name="token">A cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited returns all matching file versions ordered by path and then version time.</returns>
        public async Task<IPaginatedResults<IListFileVersion>> ListFileVersionsAsync(IEnumerable<string> paths, long[]? filesetIds, long offset, long limit, CancellationToken token)
        {
            var pathList = (paths ?? []).Where(x => !string.IsNullOrEmpty(x)).Distinct().ToList();
            if (pathList.Count == 0)
                return new PaginatedResults<IListFileVersion>(0, (int)(limit > 0 ? limit : long.MaxValue), 0, 0, Enumerable.Empty<IListFileVersion>());

            if (offset != 0 && limit <= 0)
                throw new ArgumentException("Cannot use offset without limit specified.", nameof(offset));
            if (limit <= 0)
                limit = long.MaxValue;

            // A path is stored split into a prefix and a name (PathPrefix.Prefix || FileLookup.Path),
            // so match on the joined value. The prefix ids narrow the lookup to the index on FileLookup.
            var prefixIds = await GetPrefixIdsAsync(pathList.Select(x => SplitIntoPrefixAndName(x).Key).Distinct(), token)
                .ToListAsync(token)
                .ConfigureAwait(false);
            if (prefixIds.Count == 0)
                return new PaginatedResults<IListFileVersion>(0, limit > int.MaxValue ? int.MaxValue : (int)limit, 0, 0, Enumerable.Empty<IListFileVersion>());

            await using var cmd = m_connection.CreateCommand();

            var countWhere = @"WHERE ""fl"".""PrefixID"" IN (@PrefixIds) AND (""pp"".""Prefix"" || ""fl"".""Path"") IN (@Paths)";
            if (filesetIds != null && filesetIds.Length > 0)
                countWhere += @" AND ""fe"".""FilesetID"" IN (@FilesetIds)";

            cmd.SetCommandAndParameters(@"
                SELECT ""ID""
                FROM ""Fileset""
                ORDER BY ""Timestamp"" DESC
            ");

            var versionMap = await cmd
                .ExecuteReaderEnumerableAsync(token)
                .Select((x, i) => (Version: i, FilesetId: x.ConvertValueToInt64(0)))
                .ToDictionaryAsync(x => x.FilesetId, x => x.Version, cancellationToken: token)
                .ConfigureAwait(false);

            await using var filesetIdTable = filesetIds != null && filesetIds.Length > 0
                ? await TemporaryDbValueList.CreateAsync(this, filesetIds, token).ConfigureAwait(false)
                : null;
            await using var pathsTable = await TemporaryDbValueList.CreateAsync(this, pathList, token)
                .ConfigureAwait(false);
            await using var prefixIdsTable = await TemporaryDbValueList.CreateAsync(this, prefixIds, token)
                .ConfigureAwait(false);

            // Then fetch the actual data
            var fetchSql = @$"
                SELECT
                    ""fe"".""FilesetID"",
                    ""f"".""Timestamp"",
                    ""pp"".""Prefix"" || ""fl"".""Path"" AS ""FullPath"",
                    COALESCE(""b"".""Length"", 0) AS ""Size"",
                    CASE
                        WHEN ""fl"".""BlocksetID"" = @FolderBlocksetId
                        THEN 1
                        ELSE 0
                    END AS ""IsDirectory"",
                    CASE
                        WHEN ""fl"".""BlocksetID"" = @SymlinkBlocksetId
                        THEN 1
                        ELSE 0
                    END AS ""IsSymlink"",
                    ""fe"".""Lastmodified"",
                    ""b"".""FullHash"" AS ""Hash"",
                    ""mb"".""FullHash"" AS ""MetadataHash""
                FROM ""FilesetEntry"" ""fe""
                INNER JOIN ""FileLookup"" ""fl""
                    ON ""fe"".""FileID"" = ""fl"".""ID""
                INNER JOIN ""PathPrefix"" ""pp""
                    ON ""fl"".""PrefixID"" = ""pp"".""ID""
                INNER JOIN ""Fileset"" ""f""
                    ON ""fe"".""FilesetID"" = ""f"".""ID""
                LEFT JOIN ""Blockset"" ""b""
                    ON ""fl"".""BlocksetID"" = ""b"".""ID""
                LEFT JOIN ""Metadataset"" ""m""
                    ON ""fl"".""MetadataID"" = ""m"".""ID""
                LEFT JOIN ""Blockset"" ""mb""
                    ON ""m"".""BlocksetID"" = ""mb"".""ID""
                {countWhere}
                ORDER BY
                    ""pp"".""Prefix"" ASC,
                    ""fl"".""Path"" ASC,
                    ""f"".""Timestamp"" ASC
                LIMIT @limit
                OFFSET @offset
            ";

            cmd.SetCommandAndParameters(fetchSql)
                .SetParameterValue("@FolderBlocksetId", FOLDER_BLOCKSET_ID)
                .SetParameterValue("@SymlinkBlocksetId", SYMLINK_BLOCKSET_ID)
                .SetParameterValue("@limit", limit)
                .SetParameterValue("@offset", offset);

            await cmd.ExpandInClauseParameterMssqliteAsync("@PrefixIds", prefixIdsTable, token)
                .ConfigureAwait(false);
            await cmd.ExpandInClauseParameterMssqliteAsync("@Paths", pathsTable, token)
                .ConfigureAwait(false);

            if (filesetIdTable != null)
                await cmd.ExpandInClauseParameterMssqliteAsync("@FilesetIds", filesetIdTable, token)
                    .ConfigureAwait(false);

            var results = new List<IListFileVersion>();
            await foreach (var rd in cmd.ExecuteReaderEnumerableAsync(token).ConfigureAwait(false))
            {
                var version = versionMap[rd.ConvertValueToInt64(0, -1)];
                var time = ParseFromEpochSeconds(rd.ConvertValueToInt64(1, 0));
                var path = rd.ConvertValueToString(2) ?? string.Empty;
                var size = rd.ConvertValueToInt64(3, 0);
                var isDirectory = rd.GetInt32(4) != 0;
                var isSymlink = rd.GetInt32(5) != 0;
                var lastModified = new DateTime(rd.ConvertValueToInt64(6, 0), DateTimeKind.Utc);

                results.Add(new ListFileVersion(
                    version,
                    time,
                    path,
                    size,
                    isDirectory,
                    isSymlink,
                    lastModified,
                    rd.ConvertValueToString(7),
                    rd.ConvertValueToString(8)
                ));
            }

            long totalCount;
            if (offset != 0)
            {
                // Only calculate the total for the first query
                totalCount = -1;
            }
            else if (results.Count < limit)
            {
                // A page that is not full holds all the results, so we already know the total.
                // A full page may have more results after it, so those are counted below
                totalCount = results.Count;
            }
            else
            {
                // Get total count
                var countSql = @"
                    SELECT COUNT(*)
                    FROM ""FilesetEntry"" ""fe""
                    INNER JOIN ""FileLookup"" ""fl""
                        ON ""fe"".""FileID"" = ""fl"".""ID""
                    INNER JOIN ""PathPrefix"" ""pp""
                        ON ""fl"".""PrefixID"" = ""pp"".""ID""
                ";

                cmd.SetCommandAndParameters(countSql + "\n" + countWhere);

                await cmd.ExpandInClauseParameterMssqliteAsync("@PrefixIds", prefixIdsTable, token)
                    .ConfigureAwait(false);
                await cmd.ExpandInClauseParameterMssqliteAsync("@Paths", pathsTable, token)
                    .ConfigureAwait(false);

                if (filesetIdTable != null)
                    await cmd.ExpandInClauseParameterMssqliteAsync("@FilesetIds", filesetIdTable, token)
                        .ConfigureAwait(false);

                totalCount = await cmd.ExecuteScalarInt64Async(0, token)
                    .ConfigureAwait(false);
            }

            var intLimit = limit > int.MaxValue ? int.MaxValue : (int)limit;
            var totalPages = GetTotalPages(totalCount, limit);

            return new PaginatedResults<IListFileVersion>(
                (int)(offset / limit),
                intLimit,
                totalPages,
                totalCount,
                results
            );
        }

        /// <summary>
        /// Builds a SQL condition that checks if any metadata search key matches the given filter part.
        /// </summary>
        private static string BuildMetadataCondition(string propName, bool caseSensitive, bool isWildcard)
        {
            var conditions = new List<string>();
            foreach (var key in METADATA_SEARCH_KEYS)
            {
                var extract = $"json_extract(md.\"Content\", '$.\"{key}\"')";
                if (isWildcard)
                {
                    if (caseSensitive)
                        conditions.Add($"{extract} GLOB {propName}");
                    else
                        conditions.Add($"duplicati_lower_unicode({extract}) GLOB duplicati_lower_unicode({propName})");
                }
                else
                {
                    if (caseSensitive)
                        conditions.Add($"instr({extract}, {propName}) > 0");
                    else
                        conditions.Add($"instr(duplicati_lower_unicode({extract}), duplicati_lower_unicode({propName})) > 0");
                }
            }
            return string.Join("\n                                OR ", conditions);
        }

        /// <summary>
        /// Searches for file versions matching a filter in the specified folders.
        /// </summary>
        /// <param name="pathprefixes">The folders to search in, each with a trailing directory separator; entries in these folders and below them are searched. Searches everything if empty.</param>
        /// <param name="filter">The filter to match against file paths.</param>
        /// <param name="filesetIds">Optional fileset IDs to restrict the search to.</param>
        /// <param name="searchMetadata">Whether to also search in metadata JSON values.</param>
        /// <param name="offset">The offset for pagination.</param>
        /// <param name="limit">The limit for pagination.</param>
        /// <param name="token"> A cancellation token to cancel the operation.</param>
        /// <returns>A task that when awaited returns all matching file versions ordered by path and then version time.</returns>
        public async Task<IPaginatedResults<ISearchFileVersion>> SearchEntriesAsync(IEnumerable<string>? pathprefixes, IFilter filter, bool caseSensitive, long[]? filesetIds, bool searchMetadata, long offset, long limit, CancellationToken token)
        {
            if (!caseSensitive)
                RegisterLowerUnicodeFunction(m_connection);

            if (offset != 0 && limit <= 0)
                throw new ArgumentException("Cannot use offset without limit specified.", nameof(offset));
            if (limit <= 0)
                limit = long.MaxValue;

            await using var filesetIdTable = filesetIds != null && filesetIds.Length > 0
                ? await TemporaryDbValueList.CreateAsync(this, filesetIds, token)
                    .ConfigureAwait(false)
                : null;

            await using var cmd = m_connection.CreateCommand();

            // Analyze the filter to determine the default behavior
            FilterExpression.AnalyzeFilters(filter, out var includes, out var excludes);
            var defaultExclude = includes && !excludes; // true = exclude unmatched, false = include unmatched
            var defaultBehavior = defaultExclude ? 1 : 0;

            var filterProps = new Dictionary<string, object?>();
            var caseWhenParts = new List<string>();

            var filterExpressions = new List<FilterExpression>();
            if (filter is FilterExpression fe)
            {
                filterExpressions.Add(fe);
            }
            else if (filter is JoinedFilterExpression jfe)
            {
                var work = new Queue<IFilter>([jfe.First, jfe.Second]);
                while (work.Count > 0)
                {
                    var current = work.Dequeue();
                    if (current is FilterExpression fe1)
                    {
                        filterExpressions.Add(fe1);
                    }
                    else if (current is JoinedFilterExpression jfe1)
                    {
                        work.Enqueue(jfe1.First);
                        work.Enqueue(jfe1.Second);
                    }
                    else
                    {
                        throw new UserInformationException($"Filter type {current.GetType()} is not supported.", "FilterTypeNotSupported");
                    }
                }
            }

            foreach (var filterExpression in filterExpressions)
            {
                if (filterExpression.Type == FilterType.Empty)
                {
                    // No additional CASE needed
                }
                else if (filterExpression.Type == FilterType.Simple)
                {
                    var parts = filterExpression.GetSimpleList();
                    foreach (var part in parts)
                    {
                        var propName = $"@Part{Library.Utility.Utility.FormatInvariantValue(filterProps.Count)}";
                        filterProps[propName] = part;
                        if (caseSensitive)
                        {
                            caseWhenParts.Add($@"
                                WHEN instr(pp.""Prefix"" || fl.""Path"", {propName}) > 0
                                THEN {(filterExpression.Result ? "0" : "1")}
                            ");
                            if (searchMetadata)
                            {
                                caseWhenParts.Add($@"
                                    WHEN md.""Content"" IS NOT NULL AND (
                                        {BuildMetadataCondition(propName, true, false)}
                                    )
                                    THEN {(filterExpression.Result ? "0" : "1")}
                                ");
                            }
                        }
                        else
                        {
                            caseWhenParts.Add($@"
                                WHEN instr(duplicati_lower_unicode(pp.""Prefix"" || fl.""Path""), duplicati_lower_unicode({propName})) > 0
                                THEN {(filterExpression.Result ? "0" : "1")}
                            ");
                            if (searchMetadata)
                            {
                                caseWhenParts.Add($@"
                                    WHEN md.""Content"" IS NOT NULL AND (
                                        {BuildMetadataCondition(propName, false, false)}
                                    )
                                    THEN {(filterExpression.Result ? "0" : "1")}
                                ");
                            }
                        }
                    }
                }
                else if (filterExpression.Type == FilterType.Wildcard)
                {
                    var parts = filterExpression.GetSimpleList();
                    foreach (var part in parts)
                    {
                        var propName = $"@Part{Library.Utility.Utility.FormatInvariantValue(filterProps.Count)}";
                        filterProps[propName] = part;
                        if (caseSensitive)
                        {
                            caseWhenParts.Add($@"
                            WHEN pp.""Prefix"" || fl.""Path"" GLOB {propName}
                            THEN {(filterExpression.Result ? "0" : "1")}
                        ");
                            if (searchMetadata)
                            {
                                caseWhenParts.Add($@"
                                    WHEN md.""Content"" IS NOT NULL AND (
                                        {BuildMetadataCondition(propName, true, true)}
                                    )
                                    THEN {(filterExpression.Result ? "0" : "1")}
                                ");
                            }
                        }
                        else
                        {
                            caseWhenParts.Add($@"
                                WHEN duplicati_lower_unicode(pp.""Prefix"" || fl.""Path"") GLOB duplicati_lower_unicode({propName})
                                THEN {(filterExpression.Result ? "0" : "1")}
                            ");
                            if (searchMetadata)
                            {
                                caseWhenParts.Add($@"
                                    WHEN md.""Content"" IS NOT NULL AND (
                                        {BuildMetadataCondition(propName, false, true)}
                                    )
                                    THEN {(filterExpression.Result ? "0" : "1")}
                                ");
                            }
                        }
                    }
                }
                else
                {
                    throw new UserInformationException($"Filter type {filterExpression.Type} is not supported.", "FilterTypeNotSupported");
                }
            }

            // Build WHERE clauses
            var whereClauses = new List<string>();

            // The prefixes at or below a folder sort in [folder, folder with its last character stepped
            // up): "...\f1\" .. "...\f1]" and ".../f1/" .. ".../f10", so the range holds the folder and everything
            // under it and nothing beside it ("...\f10\" sorts before "...\f1\"). The bounds reach both
            // queries through filterProps.
            var folderClauses = new List<string>();
            foreach (var folder in (pathprefixes ?? []).Where(x => !string.IsNullOrEmpty(x)))
            {
                var lower = $"@FolderLower{Library.Utility.Utility.FormatInvariantValue(folderClauses.Count)}";
                var upper = $"@FolderUpper{Library.Utility.Utility.FormatInvariantValue(folderClauses.Count)}";
                filterProps[lower] = folder;
                filterProps[upper] = folder[..^1] + (char)(folder[^1] + 1);
                folderClauses.Add($@"(""pp"".""Prefix"" >= {lower} AND ""pp"".""Prefix"" < {upper})");
            }
            if (folderClauses.Count > 0)
                whereClauses.Add("(" + string.Join(" OR ", folderClauses) + ")");
            if (filesetIdTable != null)
                whereClauses.Add(@"fe.""FilesetID"" IN (@FilesetIds)");

            if (caseWhenParts.Any())
            {
                whereClauses.Add($@"
                    COALESCE(
                        CASE
                            {string.Join("\n                ", caseWhenParts)}
                            ELSE NULL
                        END,
                        @DefaultBehavior
                    ) = 0
                ");
            }
            else
            {
                // No CASE parts, fallback to default behavior directly
                if (defaultBehavior == 1)
                {
                    // Default is EXCLUDE -> exclude everything
                    whereClauses.Add("0 = 1");
                }
            }

            var whereClause = string.Join("\n  AND ", whereClauses);

            cmd.SetCommandAndParameters(@"
                SELECT ""ID""
                FROM ""Fileset""
                ORDER BY ""Timestamp"" DESC
            ");

            var versionMap = await cmd
                .ExecuteReaderEnumerableAsync(token)
                .Select((x, i) => (Version: i, FilesetId: x.ConvertValueToInt64(0)))
                .ToDictionaryAsync(x => x.FilesetId, x => x.Version, cancellationToken: token)
                .ConfigureAwait(false);

            // Fetch results
            var fetchSql = $@"
                SELECT
                    ""fe"".""FileID"",
                    ""fe"".""FilesetID"",
                    ""f"".""Timestamp"",
                    ""pp"".""Prefix"" || ""fl"".""Path"" AS ""FullPath"",
                    COALESCE(""b"".""Length"", 0) AS ""Size"",
                    CASE
                        WHEN ""fl"".""BlocksetID"" = @FolderBlocksetId
                        THEN 1
                        ELSE 0
                    END AS ""IsDirectory"",
                    CASE
                        WHEN ""fl"".""BlocksetID"" = @SymlinkBlocksetId
                        THEN 1
                        ELSE 0
                    END AS ""IsSymlink"",
                    ""fe"".""Lastmodified""
                FROM ""FilesetEntry"" ""fe""
                INNER JOIN ""FileLookup"" ""fl""
                    ON ""fe"".""FileID"" = ""fl"".""ID""
                INNER JOIN ""Fileset"" ""f""
                    ON ""fe"".""FilesetID"" = ""f"".""ID""
                LEFT JOIN ""Blockset"" ""b""
                    ON ""fl"".""BlocksetID"" = ""b"".""ID""
                LEFT JOIN ""Metadataset"" ""md""
                    ON ""fl"".""MetadataID"" = ""md"".""ID""
                INNER JOIN ""PathPrefix"" ""pp""
                    ON ""fl"".""PrefixID"" = ""pp"".""ID""
                WHERE {whereClause}
                ORDER BY
                    ""pp"".""Prefix"" ASC,
                    ""fl"".""Path"" ASC,
                    ""f"".""Timestamp"" ASC
                LIMIT @limit
                OFFSET @offset
            ";

            cmd.SetCommandAndParameters(fetchSql)
               .SetParameterValues(filterProps)
               .SetParameterValue("@FolderBlocksetId", FOLDER_BLOCKSET_ID)
               .SetParameterValue("@SymlinkBlocksetId", SYMLINK_BLOCKSET_ID)
               .SetParameterValue("@limit", limit)
               .SetParameterValue("@offset", offset);

            // The parameter is only in the query when there are filter parts
            if (caseWhenParts.Count > 0)
                cmd.SetParameterValue("@DefaultBehavior", defaultBehavior);

            if (filesetIdTable != null)
                await cmd.ExpandInClauseParameterMssqliteAsync("@FilesetIds", filesetIdTable, token)
                    .ConfigureAwait(false);

            var results = new List<ISearchFileVersion>();
            await foreach (var rd in cmd.ExecuteReaderEnumerableAsync(token).ConfigureAwait(false))
            {
                var id = rd.ConvertValueToInt64(0, -1);
                var version = versionMap[rd.ConvertValueToInt64(1, -1)];
                // Fileset timestamps are stored as Unix seconds, unlike the ticks of Lastmodified below
                var time = ParseFromEpochSeconds(rd.ConvertValueToInt64(2, 0));
                var path = rd.ConvertValueToString(3) ?? string.Empty;
                var size = rd.ConvertValueToInt64(4, 0);
                var isDirectory = rd.GetInt32(5) != 0;
                var isSymlink = rd.GetInt32(6) != 0;
                var lastModified = new DateTime(rd.ConvertValueToInt64(7, 0), DateTimeKind.Utc);

                // We cannot know exactly where the match occurred here
                // (unless we do another pass), so just use Range(0,0) for now
                results.Add(new SearchFileVersion(id, version, time, path, size, isDirectory, isSymlink, lastModified, new Range(0, 0), null));
            }

            long totalCount;
            if (offset != 0)
            {
                // Only calculate the total for the first query
                totalCount = -1;
            }
            else if (results.Count < limit)
            {
                // A page that is not full holds all the results, so we already know the total.
                // A full page may have more results after it, so those are counted below
                totalCount = results.Count;
            }
            else
            {
                // Calculate the total
                var countSql = $@"
                    SELECT COUNT(*)
                    FROM ""FilesetEntry"" ""fe""
                    INNER JOIN ""FileLookup"" ""fl""
                        ON ""fe"".""FileID"" = ""fl"".""ID""
                    LEFT JOIN ""Metadataset"" ""md""
                        ON ""fl"".""MetadataID"" = ""md"".""ID""
                    INNER JOIN ""PathPrefix"" ""pp""
                        ON ""fl"".""PrefixID"" = ""pp"".""ID""
                    WHERE {whereClause}
                ";

                cmd.SetCommandAndParameters(countSql)
                   .SetParameterValues(filterProps);

                if (caseWhenParts.Count > 0)
                    cmd.SetParameterValue("@DefaultBehavior", defaultBehavior);

                if (filesetIdTable != null)
                    await cmd.ExpandInClauseParameterMssqliteAsync("@FilesetIds", filesetIdTable, token)
                        .ConfigureAwait(false);

                totalCount = await cmd.ExecuteScalarInt64Async(0, token)
                    .ConfigureAwait(false);
            }

            var intLimit = limit > int.MaxValue ? int.MaxValue : (int)limit;
            var totalPages = GetTotalPages(totalCount, limit);

            return new PaginatedResults<ISearchFileVersion>(
                (int)(offset / limit),
                intLimit,
                totalPages,
                totalCount,
                results
            );
        }
    }
}
