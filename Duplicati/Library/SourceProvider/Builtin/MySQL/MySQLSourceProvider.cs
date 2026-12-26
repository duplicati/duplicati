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

using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.Builtin.PostgreSQL;


namespace Duplicati.Library.SourceProvider.Builtin.MySQL;

/// <summary>
/// A source provider that backs up one MySQL or MariaDB database by running the dump program and
/// reading its output as a stream. The rows are never written to disk, so the database can be larger
/// than the free space where the backup runs.
/// <para>
/// The entries below the mountpoint are:
/// <c>definitions</c>, the statements that create the tables, and the sequences of MariaDB;
/// <c>programs</c>, those that create the triggers, events, functions and procedures;
/// <c>views</c>, those that create the views;
/// and <c>tables/&lt;table&gt;.sql</c>, the rows of each table as INSERT statements, cut into padded
/// segments (see <see cref="MySQLRowSegmenter"/>).
/// </para>
/// <para>
/// The rows of all tables are from one snapshot, for tables of a transactional engine such as InnoDB.
/// They can only be read once and in the order they are listed, see <see cref="ISequentialSourceProvider"/>.
/// </para>
/// </summary>
public sealed class MySQLSourceProvider : ISourceProviderModule, ISequentialSourceProvider
{
    private static readonly string LOGTAG = Logging.Log.LogTagFromType<MySQLSourceProvider>();

    /// <summary>The name of the entry with the statements that create the tables</summary>
    public const string DefinitionsName = "definitions";
    /// <summary>The name of the entry with the statements that create the triggers, events and routines</summary>
    public const string ProgramsName = "programs";
    /// <summary>The name of the entry with the statements that create the views</summary>
    public const string ViewsName = "views";
    /// <summary>The name of the folder with the rows of the tables</summary>
    public const string TablesFolderName = "tables";
    /// <summary>What the entry name of a table ends with; a period in the name of a table is escaped</summary>
    public const string TableExtension = ".sql";

    /// <summary>The prefix of the metadata the provider records</summary>
    public const string MetadataPrefix = "mysql:";
    /// <summary>The metadata with the type of an entry</summary>
    public const string MetadataType = MetadataPrefix + "Type";
    /// <summary>The metadata with the id of the dump an entry came from; entries of one consistent dump share it</summary>
    public const string MetadataRunId = MetadataPrefix + "RunId";
    /// <summary>The metadata with the name of a table</summary>
    public const string MetadataTable = MetadataPrefix + "Table";
    /// <summary>The metadata with the way the rows are written</summary>
    public const string MetadataSegmentScheme = MetadataPrefix + "SegmentScheme";
    /// <summary>The metadata with the block size the segments are padded to</summary>
    public const string MetadataSegmentBlockSize = MetadataPrefix + "SegmentBlockSize";
    /// <summary>The metadata with the version of the server</summary>
    public const string MetadataServerVersion = MetadataPrefix + "ServerVersion";
    /// <summary>The metadata with the version of the dump program</summary>
    public const string MetadataClientVersion = MetadataPrefix + "ClientVersion";
    /// <summary>The metadata with the size of the database on the server, in bytes</summary>
    public const string MetadataDatabaseSize = MetadataPrefix + "DatabaseSize";
    /// <summary>The metadata with the database name</summary>
    public const string MetadataDatabase = MetadataPrefix + "Database";

    /// <summary>The type of the root entry</summary>
    public const string TypeDatabase = "Database";
    /// <summary>The type of the entries with statements that create objects</summary>
    public const string TypeStatements = "Statements";
    /// <summary>The type of the folder with the tables</summary>
    public const string TypeTables = "Tables";
    /// <summary>The type of a table entry</summary>
    public const string TypeTable = "Table";

    /// <summary>How often the dump is started again when a table was changed while it started</summary>
    private const int MaxStartAttempts = 3;

    private readonly string m_mountPoint;
    private readonly Dictionary<string, string?> m_rawOptions;
    private MySQLDumpSession? m_session;
    private MySQLOptions? m_options;
    private MySQLSourceEntry? m_root;

    /// <summary>
    /// Creates the provider for listing its options
    /// </summary>
    public MySQLSourceProvider()
    {
        m_mountPoint = string.Empty;
        m_rawOptions = [];
    }

    /// <summary>
    /// Creates the provider for a source
    /// </summary>
    /// <param name="url">The source URL; its options are already among <paramref name="options"/></param>
    /// <param name="mountPoint">The path the database is placed at in the backup</param>
    /// <param name="options">The backup options, with those of the URL</param>
    public MySQLSourceProvider(string url, string mountPoint, Dictionary<string, string?> options)
    {
        m_mountPoint = mountPoint;
        m_rawOptions = options;
    }

    /// <inheritdoc />
    public string Key => MySQLOptions.Scheme;
    /// <inheritdoc />
    public string DisplayName => Strings.MySQLSourceProvider.DisplayName;
    /// <inheritdoc />
    public string Description => Strings.MySQLSourceProvider.Description;
    /// <inheritdoc />
    public IList<ICommandLineArgument> SupportedCommands => MySQLOptions.SupportedCommands;
    /// <inheritdoc />
    public string MountedPath => m_mountPoint;
    /// <summary>
    /// The metadata is kept in the database, so a client can see what kind of source the
    /// backup holds without reading the remote volumes
    /// </summary>
    public bool NeedsStoredMetadata => true;
    /// <inheritdoc />
    public bool NeedsCaseSensitiveFilters => true;

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        // Kept until the provider is disposed, as the dump runs with them for as long as it is read
        m_session?.Dispose();
        m_session = null;
        m_options?.Dispose();
        var options = m_options = MySQLOptions.Parse(m_rawOptions);

        var client = await MySQLClientTools.LocateAsync(MySQLClientTools.ClientNames, false, options, cancellationToken).ConfigureAwait(false);
        var server = await MySQLClientTools.GetServerInfoAsync(client, options, cancellationToken).ConfigureAwait(false);

        // A source that is listed to be shown is read from the catalog, and no dump is started
        if (options.EnumerationMode)
        {
            var listed = await MySQLClientTools.ListTablesAsync(client, false, options, cancellationToken).ConfigureAwait(false);
            m_root = MySQLSourceEntry.CreateTree(m_mountPoint, options, listed, null, null, DateTime.UtcNow);
            return;
        }

        // Refused before the dump starts, so nothing of a database that is too large is read
        if (options.MaxDatabaseSize is { } maxDatabaseSize && server.DatabaseSize > maxDatabaseSize)
            throw new UserInformationException(
                Strings.MySQLSourceProvider.DatabaseTooLarge(
                    options.Database,
                    Library.Utility.Utility.FormatSizeString(server.DatabaseSize),
                    Library.Utility.Utility.FormatSizeString(maxDatabaseSize),
                    MySQLOptions.MaxDatabaseSizeOption),
                MySQLEventIds.DatabaseTooLarge);

        // Each kind of server has objects the program of the other does not know
        var dump = await MySQLClientTools.LocateAsync(MySQLClientTools.DumpNames, server.IsMariaDB, options, cancellationToken).ConfigureAwait(false);
        if (dump.IsMariaDB != server.IsMariaDB)
            Logging.Log.WriteInformationMessage(LOGTAG, "OtherDumpProgram", "The server version is \"{0}\" and the dump is made with \"{1}\". Install the client programs of the server if the backup fails or misses something.", server.FullVersion, dump.Version);

        await WarnAboutHiddenProgramsAsync(client, options, cancellationToken).ConfigureAwait(false);

        // The server ends a connection it cannot write to for longer than its timeout, which happens when the
        // backup waits for an upload or reads another source. The program of MySQL raises the timeout for its
        // session; that of MariaDB does not, and has no option that does.
        string? lostConnectionHint = null;
        if (dump.IsMariaDB)
        {
            var writeTimeout = await MySQLClientTools.ReadWriteTimeoutAsync(client, options, cancellationToken).ConfigureAwait(false);
            lostConnectionHint = Strings.MySQLSourceProvider.WriteTimeoutHint(writeTimeout);
            if (writeTimeout < MySQLClientTools.ShortWriteTimeout)
                Logging.Log.WriteInformationMessage(LOGTAG, "ShortWriteTimeout", "{0}", lostConnectionHint);
        }

        for (var attempt = 1; ; attempt++)
        {
            var columns = await MySQLClientTools.ReadColumnsAsync(client, options, cancellationToken).ConfigureAwait(false);
            var viewNames = await MySQLClientTools.ListTablesAsync(client, true, options, cancellationToken).ConfigureAwait(false);
            var definitions = await MySQLClientTools.DumpAsync(dump, MySQLClientTools.BuildTableDefinitionArguments(dump, options, viewNames), options, cancellationToken).ConfigureAwait(false);
            var programs = await MySQLClientTools.DumpAsync(dump, MySQLClientTools.BuildProgramArguments(dump, options), options, cancellationToken).ConfigureAwait(false);
            // Without the names of the views the program would dump every table. The entry is never empty, so it is always restored.
            var views = viewNames.Count == 0 ? "-- no views\n"u8.ToArray() : await MySQLClientTools.DumpAsync(dump, MySQLClientTools.BuildViewArguments(dump, options, viewNames), options, cancellationToken).ConfigureAwait(false);

            // The rows of the tables the filter leaves out are not read from the server at all; a restore
            // still creates the tables, empty
            var tables = MySQLText.ParseTables(definitions).Select(x => x.Table).ToList();
            var leftOut = TablesLeftOut(options.Filter, m_mountPoint, tables);

            // The program of MariaDB writes values for generated columns, which MariaDB ignores and MySQL
            // refuses. The backup would look complete, and the rows could not be restored.
            if (dump.IsMariaDB && !server.IsMariaDB)
            {
                var generated = (await MySQLClientTools.ListTablesWithGeneratedColumnsAsync(client, options, cancellationToken).ConfigureAwait(false))
                    .Intersect(tables, StringComparer.Ordinal).Except(leftOut, StringComparer.Ordinal).ToList();
                if (generated.Count > 0)
                    throw new UserInformationException(Strings.MySQLSourceProvider.GeneratedColumns(string.Join(", ", generated), MySQLOptions.ClientPathOption), MySQLEventIds.OtherDumpProgram);
            }

            m_session = await MySQLDumpSession.StartAsync(
                MySQLClientTools.Start(dump.Name, MySQLClientTools.BuildStartInfo(dump, MySQLClientTools.BuildRowArguments(dump, options, leftOut), options)),
                tables.Select(x => (x, columns.GetValueOrDefault(x, []).Select(y => y.Name))),
                lostConnectionHint,
                cancellationToken).ConfigureAwait(false);

            // A table that was changed after the statements that create it were read, and before the
            // snapshot, would have rows that do not fit the table
            var current = await MySQLClientTools.ReadColumnsAsync(client, options, cancellationToken).ConfigureAwait(false);
            var changed = tables.Where(x => !columns.GetValueOrDefault(x, []).SequenceEqual(current.GetValueOrDefault(x, []))).ToList();
            if (changed.Count > 0 && attempt < MaxStartAttempts)
            {
                m_session.Dispose();
                m_session = null;
                continue;
            }

            if (changed.Count > 0)
                Logging.Log.WriteWarningMessage(LOGTAG, "TablesChanged", null, "These tables were changed while the dump of the database started, and may not be possible to restore from this backup: {0}", string.Join(", ", changed));

            var statements = new MySQLSourceEntry.Statements(definitions, programs, views, server, dump.Version, Guid.NewGuid().ToString("N"));
            m_root = MySQLSourceEntry.CreateTree(m_mountPoint, options, tables.Except(leftOut, StringComparer.Ordinal), statements, m_session, DateTime.UtcNow);
            return;
        }
    }

    /// <summary>
    /// Warns when the user may not see the triggers, or the functions and procedures. The dump program
    /// leaves out what the user has no right to at all without an error, while other missing rights
    /// fail the dump.
    /// </summary>
    private static async Task WarnAboutHiddenProgramsAsync(MySQLClientTools.ClientProgram client, MySQLOptions options, CancellationToken cancellationToken)
    {
        var grants = await MySQLClientTools.ReadGrantsAsync(client, options, cancellationToken).ConfigureAwait(false);
        if (!grants.Any(x => GrantsTriggers(x, options.Database)))
            Logging.Log.WriteWarningMessage(LOGTAG, "TriggersNotReadable", null, "The user {0} was not found to have the TRIGGER privilege on the database {1}. Triggers the user cannot see are missing in the backup.", options.Username, options.Database);
        if (!grants.Any(x => GrantsRoutines(x, options.Database)))
            Logging.Log.WriteWarningMessage(LOGTAG, "RoutinesNotReadable", null, "The user {0} was not found to have a privilege that shows the functions and procedures of the database {1}, such as SHOW_ROUTINE on MySQL, or SHOW CREATE ROUTINE on MariaDB. Functions and procedures the user cannot see are missing in the backup.", options.Username, options.Database);
    }

    /// <summary>
    /// Tells whether a grant includes the right to see the triggers of a database
    /// </summary>
    /// <param name="grant">The grant, as the server writes it</param>
    /// <param name="database">The database</param>
    /// <returns>True when the grant includes triggers</returns>
    public static bool GrantsTriggers(string grant, string database)
        => GrantCovers(grant, database, (privileges, _) => privileges.Contains("TRIGGER", StringComparison.Ordinal));

    /// <summary>
    /// Tells whether a grant includes a right that shows that a database has functions and procedures.
    /// A right that shows them without their statements is enough, as the dump then fails.
    /// </summary>
    /// <param name="grant">The grant, as the server writes it</param>
    /// <param name="database">The database</param>
    /// <returns>True when the grant includes functions and procedures</returns>
    public static bool GrantsRoutines(string grant, string database)
        => GrantCovers(grant, database, (privileges, everywhere) => privileges.Contains("ROUTINE", StringComparison.Ordinal)
            || privileges.Contains("EXECUTE", StringComparison.Ordinal)
            || (everywhere && privileges.Contains("SELECT", StringComparison.Ordinal)))
            || GrantsRoutineTable(grant);

    /// <summary>
    /// Tells whether a grant is for reading the table where MariaDB keeps the functions and procedures
    /// of every database. Before MariaDB 11.3 this is the narrowest right that shows them.
    /// </summary>
    private static bool GrantsRoutineTable(string grant)
    {
        var on = grant.IndexOf(RoutineTable, StringComparison.Ordinal);
        return on >= 0
            && grant.StartsWith("GRANT ", StringComparison.Ordinal)
            && grant.Substring("GRANT ".Length, on - "GRANT ".Length).Split(',', StringSplitOptions.TrimEntries).Any(x => x is "SELECT" or "ALL PRIVILEGES");
    }

    /// <summary>
    /// Tells whether a grant includes a privilege on a whole database
    /// </summary>
    /// <param name="grant">The grant, as the server writes it</param>
    /// <param name="database">The database</param>
    /// <param name="privilege">The name of the privilege</param>
    /// <returns>True when the grant includes the privilege</returns>
    public static bool GrantsPrivilege(string grant, string database, string privilege)
        => GrantCovers(grant, database, (privileges, _) => privileges.Substring("GRANT ".Length).Split(',', StringSplitOptions.TrimEntries).Contains(privilege, StringComparer.Ordinal));

    /// <summary>
    /// Tells whether a grant makes the user an administrator, who has every privilege on the server.
    /// MySQL writes out every privilege instead of naming them all, with SUPER among them.
    /// </summary>
    /// <param name="grant">The grant, as the server writes it</param>
    /// <returns>True when the grant is that of an administrator</returns>
    public static bool GrantsEverything(string grant)
        => grant.StartsWith("GRANT ALL PRIVILEGES ON *.* ", StringComparison.Ordinal)
            || (grant.Contains(" ON *.* ", StringComparison.Ordinal) && GrantsPrivilege(grant, string.Empty, "SUPER"));

    /// <summary>
    /// Tells whether a grant covers a whole database with some privilege. A role can include any
    /// privilege, so a grant of a role, which names no object, is taken to do so.
    /// </summary>
    /// <param name="grant">The grant, as the server writes it</param>
    /// <param name="database">The database</param>
    /// <param name="includes">Tells whether the privileges are enough, given if they are for every database</param>
    /// <returns>True when the privilege is granted</returns>
    private static bool GrantCovers(string grant, string database, Func<string, bool, bool> includes)
    {
        var on = grant.IndexOf(" ON ", StringComparison.Ordinal);
        if (on < 0)
            return true;
        if (!grant.StartsWith("GRANT ", StringComparison.Ordinal))
            return false;

        var target = grant.AsSpan(on + 4);
        var everywhere = target.StartsWith("*.* ", StringComparison.Ordinal);
        if (!everywhere)
        {
            var name = GrantedDatabase.Match(target.ToString());
            if (!name.Success)
                return false;

            // The name is a pattern, where a backslash makes the next character a plain one
            var pattern = PatternPart.Replace(name.Groups[1].Value.Replace("``", "`"), x => x.Value switch
            {
                "%" => ".*",
                "_" => ".",
                _ => Regex.Escape(x.Value.Length == 2 ? x.Value.Substring(1) : x.Value)
            });
            if (!Regex.IsMatch(database, "^(?:" + pattern + ")\\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline))
                return false;
        }

        var privileges = grant.Substring(0, on);
        return privileges.Contains("ALL PRIVILEGES", StringComparison.Ordinal) || includes(privileges, everywhere);
    }

    /// <summary>What a grant on the table with the functions and procedures of MariaDB names</summary>
    private const string RoutineTable = " ON `mysql`.`proc` ";

    /// <summary>The database a grant is for, when it is for everything in it</summary>
    private static readonly Regex GrantedDatabase = new(@"^`((?:[^`]|``)*)`\.\* ", RegexOptions.CultureInvariant);

    /// <summary>One character of the pattern in a grant</summary>
    private static readonly Regex PatternPart = new(@"\\.|.", RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// <summary>
    /// Picks the tables a filter leaves out, by the path each table has in the backup. A table is
    /// only picked when the filter leaves out the table itself, which is how the backup decides it.
    /// </summary>
    /// <param name="filter">The filter of the backup, or null</param>
    /// <param name="mountPoint">The path of the database folder</param>
    /// <param name="tables">The tables of the database</param>
    /// <returns>The tables that are left out</returns>
    public static IReadOnlyList<string> TablesLeftOut(Library.Utility.IFilter? filter, string mountPoint, IEnumerable<string> tables)
        => filter == null || filter.Empty
            ? []
            : tables.Where(x => !Library.Utility.FilterExpression.Matches(filter, TablePath(mountPoint, x), out _)).ToList();

    /// <summary>
    /// The path a table has in the backup
    /// </summary>
    /// <param name="mountPoint">The path of the database folder</param>
    /// <param name="table">The table name</param>
    /// <returns>The path</returns>
    public static string TablePath(string mountPoint, string table)
        => Util.AppendDirSeparator(Util.AppendDirSeparator(mountPoint) + TablesFolderName) + TableEntryName(table);

    /// <summary>
    /// Builds the entry name of a table. The name is escaped, so it is valid as a file name and the
    /// only period is that of the extension.
    /// </summary>
    /// <param name="table">The table name</param>
    /// <returns>The entry name</returns>
    public static string TableEntryName(string table)
        => PostgreSQLSourceProvider.EscapeName(table) + TableExtension;

    /// <inheritdoc />
    public async Task TestAsync(CancellationToken cancellationToken)
    {
        using var options = MySQLOptions.Parse(m_rawOptions);
        var client = await MySQLClientTools.LocateAsync(MySQLClientTools.ClientNames, false, options, cancellationToken).ConfigureAwait(false);
        await MySQLClientTools.GetServerInfoAsync(client, options, cancellationToken).ConfigureAwait(false);
        await MySQLClientTools.LocateAsync(MySQLClientTools.DumpNames, false, options, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ISourceProviderEntry> EnumerateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        yield return m_root ?? throw new InvalidOperationException("The provider is not initialized");
    }

    /// <inheritdoc />
    public Task<ISourceProviderEntry?> GetEntryAsync(string path, bool isFolder, CancellationToken cancellationToken)
        => Task.FromResult<ISourceProviderEntry?>(m_root?.Find(path, isFolder));

    /// <inheritdoc />
    public void Dispose()
    {
        m_session?.Dispose();
        m_session = null;
        m_options?.Dispose();
        m_options = null;
    }
}

/// <summary>
/// An entry of the MySQL source: the database folder, the statements that create the objects, the
/// folder with the tables, or the rows of a table
/// </summary>
public sealed class MySQLSourceEntry : ISequentialSourceProviderEntry
{
    /// <summary>
    /// The statements that create the objects of the database, and where they come from
    /// </summary>
    /// <param name="Definitions">The statements that create the tables</param>
    /// <param name="Programs">The statements that create the triggers, events, functions and procedures</param>
    /// <param name="Views">The statements that create the views</param>
    /// <param name="Server">The server the dump is taken from</param>
    /// <param name="ClientVersion">The version of the dump program</param>
    /// <param name="RunId">The id of the dump</param>
    public sealed record Statements(byte[] Definitions, byte[] Programs, byte[] Views, MySQLClientTools.ServerInfo Server, string ClientVersion, string RunId);

    /// <summary>The dump the rows are read from; null for an entry that is only listed or has no rows</summary>
    private readonly MySQLDumpSession? m_session;
    private readonly string? m_table;
    private readonly byte[]? m_content;
    private readonly int m_blockSize;
    private readonly DateTime m_runStarted;
    private readonly Dictionary<string, string?> m_metadata;
    private readonly List<MySQLSourceEntry> m_children = [];

    private MySQLSourceEntry(string path, bool isFolder, bool isRoot, DateTime runStarted, Dictionary<string, string?> metadata, byte[]? content, MySQLDumpSession? session, string? table, int blockSize)
    {
        Path = path;
        IsFolder = isFolder;
        IsRootEntry = isRoot;
        m_runStarted = runStarted;
        m_metadata = metadata;
        m_content = content;
        m_session = session;
        m_table = table;
        m_blockSize = blockSize;
    }

    /// <summary>
    /// Builds the entries of a database. Without a dump the entries are the same, and cannot be read.
    /// </summary>
    /// <param name="mountPoint">The path of the database folder</param>
    /// <param name="options">The provider options</param>
    /// <param name="tables">The tables, in the order of the dump</param>
    /// <param name="statements">The statements that create the objects, or null for a database that is listed to be shown</param>
    /// <param name="session">The dump, or null for a database that is listed to be shown</param>
    /// <param name="runStarted">When the dump started</param>
    /// <returns>The root entry</returns>
    public static MySQLSourceEntry CreateTree(string mountPoint, MySQLOptions options, IEnumerable<string> tables, Statements? statements, MySQLDumpSession? session, DateTime runStarted)
    {
        var rootPath = Util.AppendDirSeparator(mountPoint);
        var tablesPath = Util.AppendDirSeparator(rootPath + MySQLSourceProvider.TablesFolderName);

        Dictionary<string, string?> Metadata(string type)
        {
            var metadata = new Dictionary<string, string?> { [MySQLSourceProvider.MetadataType] = type };
            if (statements != null)
                metadata[MySQLSourceProvider.MetadataRunId] = statements.RunId;
            return metadata;
        }

        var rootMetadata = Metadata(MySQLSourceProvider.TypeDatabase);
        rootMetadata[MySQLSourceProvider.MetadataDatabase] = options.Database;
        rootMetadata[PostgreSQLSourceProvider.MetadataExtendedType] = MySQLOptions.Scheme;
        var root = new MySQLSourceEntry(rootPath, true, true, runStarted, rootMetadata, null, null, null, 0);

        foreach (var (name, content) in new[]
        {
            (MySQLSourceProvider.DefinitionsName, statements?.Definitions),
            (MySQLSourceProvider.ProgramsName, statements?.Programs),
            (MySQLSourceProvider.ViewsName, statements?.Views),
        })
        {
            var metadata = Metadata(MySQLSourceProvider.TypeStatements);
            if (statements != null)
            {
                metadata[MySQLSourceProvider.MetadataServerVersion] = statements.Server.FullVersion;
                metadata[MySQLSourceProvider.MetadataClientVersion] = statements.ClientVersion;
                metadata[MySQLSourceProvider.MetadataDatabaseSize] = statements.Server.DatabaseSize.ToString();
            }

            root.m_children.Add(new MySQLSourceEntry(rootPath + name, false, false, runStarted, metadata, content, null, null, 0));
        }

        var folder = new MySQLSourceEntry(tablesPath, true, false, runStarted, Metadata(MySQLSourceProvider.TypeTables), null, null, null, 0);
        root.m_children.Add(folder);
        foreach (var table in tables)
        {
            var metadata = Metadata(MySQLSourceProvider.TypeTable);
            metadata[MySQLSourceProvider.MetadataTable] = table;
            if (session != null)
            {
                metadata[MySQLSourceProvider.MetadataSegmentScheme] = MySQLRowSegmenter.SchemeName;
                metadata[MySQLSourceProvider.MetadataSegmentBlockSize] = options.BlockSize.ToString();
            }

            folder.m_children.Add(new MySQLSourceEntry(tablesPath + MySQLSourceProvider.TableEntryName(table), false, false, runStarted, metadata, null, session, table, options.BlockSize));
        }

        return root;
    }

    /// <summary>
    /// Finds an entry by its path
    /// </summary>
    /// <param name="path">The path</param>
    /// <param name="isFolder">True to look for a folder</param>
    /// <returns>The entry, or null</returns>
    public MySQLSourceEntry? Find(string path, bool isFolder)
    {
        var wanted = isFolder ? Util.AppendDirSeparator(path) : path;
        if (IsFolder == isFolder && string.Equals(Path, wanted, StringComparison.Ordinal))
            return this;

        return m_children.Select(x => x.Find(path, isFolder)).FirstOrDefault(x => x != null);
    }

    /// <inheritdoc />
    public bool IsFolder { get; }
    /// <inheritdoc />
    public bool IsMetaEntry => false;
    /// <inheritdoc />
    public bool IsRootEntry { get; }
    /// <inheritdoc />
    public DateTime CreatedUtc => m_runStarted;
    /// <summary>
    /// The time of the dump, so every entry is read in every backup
    /// </summary>
    public DateTime LastModificationUtc => m_runStarted;
    /// <inheritdoc />
    public string Path { get; }
    /// <summary>
    /// The size, which is not known for the rows of a table; a negative size is one that is not known
    /// </summary>
    public long Size => IsFolder ? 0 : m_content?.Length ?? -1;
    /// <inheritdoc />
    public bool IsSymlink => false;
    /// <inheritdoc />
    public string? SymlinkTarget => null;
    /// <inheritdoc />
    public FileAttributes Attributes => IsFolder ? FileAttributes.Directory : FileAttributes.Normal;
    /// <inheritdoc />
    public bool IsSpecialFile => false;
    /// <inheritdoc />
    public bool IsCharacterDevice => false;
    /// <inheritdoc />
    public bool IsAlternateStream => false;
    /// <inheritdoc />
    public string? HardlinkTargetId => null;

    /// <inheritdoc />
    public Task<Stream> OpenRead(CancellationToken cancellationToken)
    {
        if (IsFolder)
            throw new InvalidOperationException("A folder cannot be read");

        // The statements were read when the dump started and are kept in memory
        if (m_content != null)
            return Task.FromResult<Stream>(new MemoryStream(m_content, false));

        if (m_session == null || m_table == null)
            throw new InvalidOperationException(Strings.MySQLSourceProvider.ListedEntryNotReadable(Path));

        return Task.FromResult<Stream>(new MySQLRowStream(m_session, m_table, m_blockSize, m_session.TryOpen(m_table) ? null : Strings.MySQLSourceProvider.TableOpenedTwice(Path)));
    }

    /// <inheritdoc />
    public Task<Dictionary<string, string?>> GetMinorMetadata(CancellationToken cancellationToken)
        => Task.FromResult(new Dictionary<string, string?>(m_metadata));

    /// <inheritdoc />
    public Task<bool> FileExists(string filename, CancellationToken cancellationToken)
        => Task.FromResult(m_children.Any(x => !x.IsFolder && string.Equals(System.IO.Path.GetFileName(x.Path), filename, StringComparison.Ordinal)));

    /// <inheritdoc />
    public async IAsyncEnumerable<ISourceProviderEntry> Enumerate([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        foreach (var child in m_children)
            yield return child;
    }
}
