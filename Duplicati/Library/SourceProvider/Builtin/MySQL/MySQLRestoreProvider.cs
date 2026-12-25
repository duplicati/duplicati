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

using System.Collections.Concurrent;
using System.Text;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.Builtin.PostgreSQL;

namespace Duplicati.Library.SourceProvider.Builtin.MySQL;

/// <summary>
/// The options of a restore to a MySQL or MariaDB database, read from the target URL and the restore options
/// </summary>
public sealed class MySQLRestoreOptions
{
    /// <summary>The option that selects what a restore does to the database</summary>
    public const string ModeOption = "mysql-restore-mode";
    /// <summary>The mode that restores the whole database: its tables, its rows, then its programs and views</summary>
    public const string ModeDatabase = "database";
    /// <summary>The mode that loads the rows of the restored tables into tables that exist</summary>
    public const string ModeTables = "tables";
    /// <summary>The modes a restore can run in</summary>
    public static readonly string[] Modes = [ModeDatabase, ModeTables];

    /// <summary>The option that creates a restored table that is missing, when only tables are restored</summary>
    public const string CreateTablesOption = "mysql-restore-create-tables";
    /// <summary>The option that allows a whole database restore of a version where entries come from different dumps</summary>
    public const string AllowMixedVersionsOption = "mysql-restore-allow-mixed-versions";
    /// <summary>The option that allows a whole database restore where entries are missing</summary>
    public const string AllowMissingTablesOption = "mysql-restore-allow-missing-tables";
    /// <summary>The option that creates the programs and views with the user that restores</summary>
    public const string SkipDefinersOption = "mysql-restore-skip-definers";

    /// <summary>The connection to the target database</summary>
    public required MySQLOptions Connection { get; init; }
    /// <summary>True when only the rows of the restored tables are loaded</summary>
    public required bool TablesOnly { get; init; }
    /// <summary>True when a missing table is created before its rows are loaded</summary>
    public required bool CreateTables { get; init; }
    /// <summary>True when a version with entries from different dumps may be restored as a whole database</summary>
    public required bool AllowMixedVersions { get; init; }
    /// <summary>True when a whole database may be restored without all of its entries</summary>
    public required bool AllowMissingTables { get; init; }
    /// <summary>True when the programs and views are created with the user that restores</summary>
    public required bool SkipDefiners { get; init; }
    /// <summary>True when what exists in the target may be replaced</summary>
    public required bool Overwrite { get; init; }
    /// <summary>True when the restore only reports what it would do, and nothing is written</summary>
    public required bool DryRun { get; init; }

    /// <summary>
    /// The command line arguments the restore provider supports. The options of the source are all
    /// accepted, as a restore to the database a backup was taken from is given the options of that source.
    /// </summary>
    public static IList<ICommandLineArgument> SupportedCommands =>
    [
        .. MySQLOptions.SupportedCommands,
        new CommandLineArgument(ModeOption, CommandLineArgument.ArgumentType.Enumeration, Strings.MySQLRestoreProvider.ModeShort, Strings.MySQLRestoreProvider.ModeLong, ModeDatabase, [], Modes),
        new CommandLineArgument(CreateTablesOption, CommandLineArgument.ArgumentType.Boolean, Strings.MySQLRestoreProvider.CreateTablesShort, Strings.MySQLRestoreProvider.CreateTablesLong, "false"),
        new CommandLineArgument(AllowMixedVersionsOption, CommandLineArgument.ArgumentType.Boolean, Strings.MySQLRestoreProvider.AllowMixedVersionsShort, Strings.MySQLRestoreProvider.AllowMixedVersionsLong, "false"),
        new CommandLineArgument(AllowMissingTablesOption, CommandLineArgument.ArgumentType.Boolean, Strings.MySQLRestoreProvider.AllowMissingTablesShort, Strings.MySQLRestoreProvider.AllowMissingTablesLong, "false"),
        new CommandLineArgument(SkipDefinersOption, CommandLineArgument.ArgumentType.Boolean, Strings.MySQLRestoreProvider.SkipDefinersShort, Strings.MySQLRestoreProvider.SkipDefinersLong, "false"),
    ];

    /// <summary>
    /// Reads the options. The loader of the provider has already added the options in the URL,
    /// where a value in the URL wins over the same option given to the restore.
    /// </summary>
    /// <param name="options">The restore options, with those of the URL</param>
    /// <returns>The parsed options</returns>
    public static MySQLRestoreOptions Parse(IReadOnlyDictionary<string, string?> options)
    {
        var mode = options.TryGetValue(ModeOption, out var modeValue) && !string.IsNullOrWhiteSpace(modeValue) ? modeValue : ModeDatabase;
        if (!Modes.Contains(mode, StringComparer.Ordinal))
            throw new UserInformationException(Strings.MySQLSourceProvider.InvalidOption(ModeOption, mode), MySQLEventIds.InvalidOption);

        // The legacy engine opens an entry once for each volume and writes it at the offsets of the blocks
        if (Library.Utility.Utility.ParseBoolOption(options, PostgreSQLRestoreOptions.RestoreLegacyOption))
            throw new UserInformationException(Strings.MySQLRestoreProvider.LegacyRestoreNotSupported(PostgreSQLRestoreOptions.RestoreLegacyOption), MySQLEventIds.RestoreLegacyNotSupported);

        return new MySQLRestoreOptions
        {
            Connection = MySQLOptions.Parse(options),
            TablesOnly = mode == ModeTables,
            CreateTables = Library.Utility.Utility.ParseBoolOption(options, CreateTablesOption),
            AllowMixedVersions = Library.Utility.Utility.ParseBoolOption(options, AllowMixedVersionsOption),
            AllowMissingTables = Library.Utility.Utility.ParseBoolOption(options, AllowMissingTablesOption),
            SkipDefiners = Library.Utility.Utility.ParseBoolOption(options, SkipDefinersOption),
            Overwrite = Library.Utility.Utility.ParseBoolOption(options, PostgreSQLRestoreOptions.OverwriteOption),
            DryRun = Library.Utility.Utility.ParseBoolOption(options, PostgreSQLRestoreOptions.DryRunOption) || Library.Utility.Utility.ParseBoolOption(options, PostgreSQLRestoreOptions.DryRunAliasOption),
        };
    }
}

/// <summary>
/// Restores a backup made by <see cref="MySQLSourceProvider"/> into a MySQL or MariaDB database.
/// The rows are loaded as the restore engine writes them, so nothing the size of the database is
/// written to disk.
/// <para>
/// A restore of the whole database creates the tables first, then loads the rows of each table in a
/// transaction of its own, and when everything has arrived creates the triggers, events, functions
/// and procedures, and last the views.
/// </para>
/// <para>
/// A restore of tables only loads the rows of the restored tables into tables that exist.
/// </para>
/// </summary>
public sealed class MySQLRestoreProvider : IRestoreDestinationProviderModule, IRestoreSelectionReceiver
{
    private static readonly string LOGTAG = Logging.Log.LogTagFromType<MySQLRestoreProvider>();

    /// <summary>The entries with statements, in the order they are run</summary>
    private static readonly string[] StatementNames = [MySQLSourceProvider.DefinitionsName, MySQLSourceProvider.ProgramsName, MySQLSourceProvider.ViewsName];

    /// <summary>
    /// What the client writes when a statement needs a privilege on the server, as creating a program
    /// or a view for another user does
    /// </summary>
    private const string MissingPrivilegeError = "ERROR 1227 ";

    /// <summary>How many names a message lists before it gives the number of the rest</summary>
    private const int MaxNamesListed = 10;

    /// <summary>
    /// The settings of a session that loads rows, which are those the dump was made with: the
    /// constraints are not checked, as the tables arrive in any order, a zero is not replaced by the
    /// next number, and times are in UTC. A date that does not exist, such as February 30, which a
    /// server can be set to store, is kept and not replaced by zeros. The server does not end the
    /// session while the restore waits for data.
    /// </summary>
    public const string LoadSessionSettings =
        "SET NAMES utf8mb4;\n"
        + "SET SESSION foreign_key_checks = 0, unique_checks = 0, sql_mode = 'NO_AUTO_VALUE_ON_ZERO,ALLOW_INVALID_DATES', time_zone = '+00:00', wait_timeout = 86400, net_read_timeout = 86400;\n"
        + "START TRANSACTION;\n";

    private readonly MySQLRestoreOptions? m_options;
    private readonly SemaphoreSlim m_prepareLock = new(1, 1);
    private readonly SemaphoreSlim m_createTableLock = new(1, 1);

    private MySQLClientTools.ClientProgram? m_client;
    private MySQLClientTools.ServerInfo? m_server;
    private bool m_prepared;
    private Exception? m_prepareFailure;
    private IReadOnlyList<(string Table, string Statement)> m_tables = [];

    /// <summary>The restored entries with statements, by entry name</summary>
    private readonly ConcurrentDictionary<string, byte[]> m_statements = new(StringComparer.Ordinal);
    /// <summary>The names of the table entries whose rows were committed</summary>
    private readonly ConcurrentDictionary<string, bool> m_loadedTables = new(StringComparer.Ordinal);
    /// <summary>The dump each restored entry comes from, by entry name</summary>
    private readonly ConcurrentDictionary<string, string> m_entryRunIds = new(StringComparer.Ordinal);
    /// <summary>What went wrong in steps that end after the restore engine has closed the entry</summary>
    private readonly ConcurrentQueue<string> m_failures = new();
    /// <summary>The version of the server the backup was taken from</summary>
    private volatile string? m_sourceVersion;
    /// <summary>The names of the entries the restore writes, or null when the restore engine did not tell</summary>
    private volatile IReadOnlySet<string>? m_selectedEntries;

    /// <summary>
    /// Creates an instance that only describes the provider
    /// </summary>
    public MySQLRestoreProvider()
    {
        m_options = null;
    }

    /// <summary>
    /// Creates the provider for a target
    /// </summary>
    /// <param name="url">The target URL; its options are already among <paramref name="options"/></param>
    /// <param name="options">The restore options, with those of the URL</param>
    public MySQLRestoreProvider(string url, Dictionary<string, string?> options)
    {
        m_options = MySQLRestoreOptions.Parse(options);
    }

    private MySQLRestoreOptions Options => m_options ?? throw new InvalidOperationException("The provider was created to describe itself only");
    private MySQLOptions Connection => Options.Connection;
    private MySQLClientTools.ClientProgram Client => m_client ?? throw new InvalidOperationException("The provider is not initialized");

    /// <inheritdoc />
    public string Key => MySQLOptions.Scheme;
    /// <inheritdoc />
    public string DisplayName => Strings.MySQLSourceProvider.DisplayName;
    /// <inheritdoc />
    public string Description => Strings.MySQLRestoreProvider.Description;
    /// <inheritdoc />
    public IList<ICommandLineArgument> SupportedCommands => MySQLRestoreOptions.SupportedCommands;

    /// <summary>
    /// The folder the restore engine places the entries in. A database has no folders,
    /// so this only gives the entries a common root.
    /// </summary>
    public string TargetDestination => Path.DirectorySeparatorChar + MySQLOptions.Scheme;

    /// <summary>
    /// The entries with statements are restored first, as the tables are created before their rows are loaded
    /// </summary>
    public IList<string> GetPriorityFiles()
        => StatementNames.Select(x => Path.DirectorySeparatorChar + x).ToList();

    /// <inheritdoc />
    public async Task Test(CancellationToken cancellationToken)
        => await ConnectAsync(cancellationToken).ConfigureAwait(false);

    private async Task ConnectAsync(CancellationToken cancel)
    {
        m_client = await MySQLClientTools.LocateAsync(MySQLClientTools.ClientNames, false, Connection, cancel).ConfigureAwait(false);
        m_server = await MySQLClientTools.GetServerInfoAsync(m_client, Connection, cancel).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task Initialize(CancellationToken cancel)
    {
        await ConnectAsync(cancel).ConfigureAwait(false);

        // Restoring over a database by accident cannot be undone, so it has to be asked for
        if (!Options.TablesOnly && !Options.Overwrite)
        {
            var tables = (await MySQLClientTools.ListTablesAsync(Client, false, Connection, cancel).ConfigureAwait(false)).Count
                + (await MySQLClientTools.ListTablesAsync(Client, true, Connection, cancel).ConfigureAwait(false)).Count;
            if (tables > 0)
                throw new UserInformationException(Strings.MySQLRestoreProvider.TargetNotEmpty(Connection.Database, tables), MySQLEventIds.RestoreTargetNotEmpty);
        }
    }

    /// <summary>The kinds of entries a backup of a database holds</summary>
    public enum EntryKind
    {
        /// <summary>Statements that create objects</summary>
        Statements,
        /// <summary>The rows of a table</summary>
        Table,
        /// <summary>What was read of an entry before a dump failed</summary>
        Partial
    }

    /// <summary>
    /// Tells what an entry is from its name. The folders of the path are not used, as the
    /// restore engine removes the ones every restored entry shares.
    /// </summary>
    /// <param name="path">The path the restore engine gives the entry</param>
    /// <returns>The kind of entry, its name, and for a table the name of the table</returns>
    public static (EntryKind Kind, string Name, string? Table) Classify(string path)
    {
        var name = path.Substring(path.LastIndexOfAny(['/', '\\']) + 1);
        if (StatementNames.Contains(name, StringComparer.Ordinal))
            return (EntryKind.Statements, name, null);

        // A period in the name of a table is escaped, so no table has an entry name with this suffix
        if (name.EndsWith(StreamedSource.PartialEntrySuffix, StringComparison.Ordinal))
            return (EntryKind.Partial, name, null);

        if (name.Length <= MySQLSourceProvider.TableExtension.Length || !name.EndsWith(MySQLSourceProvider.TableExtension, StringComparison.Ordinal))
            throw new UserInformationException(Strings.MySQLRestoreProvider.NotADatabaseEntry(path), MySQLEventIds.RestoreUnknownEntry);

        return (EntryKind.Table, name, PostgreSQLSourceProvider.UnescapeName(name.Substring(0, name.Length - MySQLSourceProvider.TableExtension.Length)));
    }

    /// <summary>
    /// The statements a client reads before the rows of a table
    /// </summary>
    /// <param name="table">The table</param>
    /// <param name="replaceRows">True when the rows that exist are replaced</param>
    /// <returns>The statements</returns>
    public static string BuildLoadScript(string table, bool replaceRows)
        // A truncate cannot be rolled back when the load fails
        => LoadSessionSettings + (replaceRows ? $"DELETE FROM {MySQLText.QuoteIdentifier(table)};\n" : string.Empty);

    /// <summary>
    /// Makes the target ready for the rows. Runs once; a failure is given to every caller.
    /// </summary>
    private async Task PrepareAsync(CancellationToken cancel)
    {
        await m_prepareLock.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            if (m_prepareFailure != null)
                throw m_prepareFailure;
            if (m_prepared)
                return;

            try
            {
                await PrepareCoreAsync(cancel).ConfigureAwait(false);
                m_prepared = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                m_prepareFailure = ex;
                throw;
            }
        }
        finally
        {
            m_prepareLock.Release();
        }
    }

    private async Task PrepareCoreAsync(CancellationToken cancel)
    {
        if (m_statements.TryGetValue(MySQLSourceProvider.DefinitionsName, out var definitions))
            m_tables = MySQLText.ParseTables(definitions);

        if (Options.TablesOnly)
            return;

        if (definitions == null)
            throw new UserInformationException(Strings.MySQLRestoreProvider.DefinitionsMissing, MySQLEventIds.RestoreNoDefinitions);

        // Without the run ids it cannot be told whether the entries belong together, so the restore
        // stops here, before anything is dropped or loaded, and not after the rows
        if (!Options.AllowMixedVersions && !m_entryRunIds.ContainsKey(MySQLSourceProvider.DefinitionsName))
            throw new UserInformationException(Strings.MySQLRestoreProvider.EntryRunIdsUnknown(MySQLRestoreOptions.AllowMixedVersionsOption), MySQLEventIds.RestoreMixedVersions);

        // Every table of the backup is created, and with --overwrite dropped first, so a selection
        // that leaves something out is refused before anything in the database changes
        if (m_selectedEntries is { } selected && !Options.AllowMissingTables)
        {
            var unselected = RequiredEntryNames(m_tables).Where(x => !selected.Contains(x)).Select(DisplayNameOf).ToList();
            if (unselected.Count > 0)
                throw new UserInformationException(Strings.MySQLRestoreProvider.SelectionIncomplete(ListNames(unselected), MySQLRestoreOptions.AllowMissingTablesOption), MySQLEventIds.RestoreSelectionIncomplete);
        }

        if (m_sourceVersion is { } sourceVersion && new MySQLClientTools.ServerInfo(sourceVersion, 0, false).IsMariaDB != m_server!.IsMariaDB)
            Logging.Log.WriteWarningMessage(LOGTAG, "OtherServerKind", null, "The backup is of a server with version {0} and is restored to one with version {1}. MySQL and MariaDB differ in some column types, collations and statements, and the restore fails where the target does not know one.", sourceVersion, m_server.FullVersion);

        await MySQLClientTools.RunScriptAsync(Client, definitions, Connection, cancel).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a table from its statement in the backup if the database does not have it
    /// </summary>
    private async Task CreateTableIfMissingAsync(string table, CancellationToken cancel)
    {
        if (!m_statements.ContainsKey(MySQLSourceProvider.DefinitionsName))
            throw new UserInformationException(Strings.MySQLRestoreProvider.DefinitionsNeeded(table), MySQLEventIds.RestoreNoDefinitions);

        await m_createTableLock.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var rows = await MySQLClientTools.QueryAsync(Client, "select count(*) from information_schema.tables where table_schema = database() and table_name = " + MySQLText.TextLiteral(table), Connection, cancel).ConfigureAwait(false);
            if (SingleValue(rows) != "0")
                return;

            var statement = m_tables.FirstOrDefault(x => x.Table == table).Statement
                ?? throw new UserInformationException(Strings.MySQLRestoreProvider.TableNotInBackup(table), MySQLEventIds.RestoreTableNotInBackup);
            await MySQLClientTools.RunScriptAsync(Client, Encoding.UTF8.GetBytes(LoadSessionSettings + statement + "\n"), Connection, cancel).ConfigureAwait(false);
        }
        finally
        {
            m_createTableLock.Release();
        }
    }

    private static string SingleValue(IReadOnlyList<string[]> rows)
        => rows.Count == 1 && rows[0].Length == 1 ? rows[0][0] : throw MySQLClientTools.UnexpectedAnswer();

    private async Task<Stream> OpenTableAsync(string name, string table, CancellationToken cancel)
    {
        await PrepareAsync(cancel).ConfigureAwait(false);

        if (Options.TablesOnly)
        {
            if (Options.CreateTables)
                await CreateTableIfMissingAsync(table, cancel).ConfigureAwait(false);

            if (!Options.Overwrite && SingleValue(await MySQLClientTools.QueryAsync(Client, $"select exists(select 1 from {MySQLText.QuoteIdentifier(table)})", Connection, cancel).ConfigureAwait(false)) != "0")
                throw new UserInformationException(Strings.MySQLRestoreProvider.TableHasRows(table), MySQLEventIds.RestoreTableHasRows);

            // There is no way to load rows without running the triggers, short of dropping them
            if (SingleValue(await MySQLClientTools.QueryAsync(Client, "select count(*) from information_schema.triggers where event_object_schema = database() and event_object_table = " + MySQLText.TextLiteral(table), Connection, cancel).ConfigureAwait(false)) != "0")
                Logging.Log.WriteWarningMessage(LOGTAG, "TableHasTriggers", null, "The table {0} has triggers, which run for the rows that are restored", table);
        }

        var client = MySQLClientTools.StartScript(Client, Connection);
        var stream = new MySQLTableStream(client, table, () => m_loadedTables[name] = true, failure =>
        {
            Logging.Log.WriteErrorMessage(LOGTAG, "TableIncomplete", null, "{0}", failure);
            m_failures.Enqueue(failure);
        });

        try
        {
            await stream.SendAsync(Encoding.UTF8.GetBytes(BuildLoadScript(table, Options.TablesOnly && Options.Overwrite)), cancel).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private Task<Stream> OpenAsync(string path, CancellationToken cancel)
    {
        var (kind, name, table) = Classify(path);
        switch (kind)
        {
            case EntryKind.Statements:
                return Task.FromResult<Stream>(new PostgreSQLTableOfContentsStream(data => m_statements[name] = data));
            case EntryKind.Partial:
                // What a failed dump left of a table is not a table
                Logging.Log.WriteWarningMessage(LOGTAG, "PartialEntrySkipped", null, "The entry {0} holds only the part of a table that was read before a dump failed, and is not restored to the database", path);
                return Task.FromResult<Stream>(new PostgreSQLDiscardStream());
            default:
                return OpenTableAsync(name, table!, cancel);
        }
    }

    /// <inheritdoc />
    public Task<Stream> OpenWrite(string path, CancellationToken cancel)
        => OpenAsync(path, cancel);

    /// <inheritdoc />
    public Task<Stream> OpenReadWrite(string path, CancellationToken cancel)
        => OpenAsync(path, cancel);

    /// <inheritdoc />
    public Task<Stream> OpenRead(string path, CancellationToken cancel)
        => throw new NotSupportedException(Strings.MySQLRestoreProvider.ReadNotSupported(path));

    /// <summary>
    /// Records which entries the restore writes. A restore of the whole database needs the statements
    /// that create the tables, which is refused here; whether every table is selected is only known
    /// from those, and is checked when they have been restored, before anything is dropped.
    /// </summary>
    public Task SetRestoreSelection(IReadOnlyCollection<string> targetPaths, CancellationToken cancel)
    {
        var names = targetPaths
            .Select(Classify)
            .Where(x => x.Kind != EntryKind.Partial)
            .Select(x => x.Name)
            .ToHashSet(StringComparer.Ordinal);

        if (!Options.DryRun && !Options.TablesOnly && !names.Contains(MySQLSourceProvider.DefinitionsName))
            throw new UserInformationException(Strings.MySQLRestoreProvider.DefinitionsMissing, MySQLEventIds.RestoreNoDefinitions);

        m_selectedEntries = names;
        return Task.CompletedTask;
    }

    /// <summary>
    /// The entries a restore of the whole database needs besides the statements that create the tables
    /// </summary>
    /// <param name="tables">The tables of the backup</param>
    /// <returns>The entry names</returns>
    public static IReadOnlyList<string> RequiredEntryNames(IEnumerable<(string Table, string Statement)> tables)
        => [MySQLSourceProvider.ProgramsName, MySQLSourceProvider.ViewsName, .. tables.Select(x => MySQLSourceProvider.TableEntryName(x.Table))];

    /// <summary>
    /// The name of an entry for messages: that of the table, or that of the entry
    /// </summary>
    private static string DisplayNameOf(string entryName)
        => Classify(entryName).Table ?? entryName;

    /// <summary>
    /// Nothing is reported as existing, so the restore engine writes every entry from its start to its end
    /// </summary>
    public Task<bool> FileExists(string path, CancellationToken cancel)
        => Task.FromResult(false);

    /// <inheritdoc />
    public Task<long> GetFileLength(string path, CancellationToken cancel)
        => throw new NotSupportedException(Strings.MySQLRestoreProvider.ReadNotSupported(path));

    /// <inheritdoc />
    public Task<bool> CreateFolderIfNotExists(string path, CancellationToken cancel)
        => Task.FromResult(false);

    /// <inheritdoc />
    public Task<bool> HasReadOnlyAttribute(string path, CancellationToken cancel)
        => Task.FromResult(false);

    /// <inheritdoc />
    public Task ClearReadOnlyAttribute(string path, CancellationToken cancel)
        => Task.CompletedTask;

    /// <inheritdoc />
    public Task DeleteFolder(string path, CancellationToken cancel)
        => Task.CompletedTask;

    /// <inheritdoc />
    public Task DeleteFile(string path, CancellationToken cancel)
        => Task.CompletedTask;

    /// <summary>
    /// The metadata is not applied to the database. It tells which dump an entry comes from,
    /// which shows whether the tables of a version belong together.
    /// </summary>
    public Task<bool> WriteMetadata(string path, Dictionary<string, string?> metadata, bool restoreSymlinkMetadata, bool restorePermissions, bool hasRestoredEntriesBelow, CancellationToken cancel)
    {
        if (!metadata.TryGetValue(MySQLSourceProvider.MetadataRunId, out var runId) || string.IsNullOrEmpty(runId))
            return Task.FromResult(false);
        if (!metadata.TryGetValue(MySQLSourceProvider.MetadataType, out var type))
            return Task.FromResult(false);

        if (type == MySQLSourceProvider.TypeStatements || type == MySQLSourceProvider.TypeTable)
            m_entryRunIds[Classify(path).Name] = runId;
        if (metadata.TryGetValue(MySQLSourceProvider.MetadataServerVersion, out var version) && !string.IsNullOrEmpty(version))
            m_sourceVersion = version;

        return Task.FromResult(true);
    }

    private static string ListNames(IReadOnlyCollection<string> names)
        => names.Count <= MaxNamesListed
            ? string.Join(", ", names)
            : string.Join(", ", names.Take(MaxNamesListed)) + $" (+{names.Count - MaxNamesListed})";

    /// <inheritdoc />
    public async Task Finalize(Action<double>? progressCallback, bool isComplete, CancellationToken cancel)
    {
        // A dry run writes no entries, so there is nothing to complete
        if (Options.DryRun)
            return;

        if (!isComplete)
        {
            if (!Options.TablesOnly)
                Logging.Log.WriteWarningMessage(LOGTAG, "DatabaseIncomplete", null, "The restore did not complete, so the triggers, events, functions, procedures and views of the database {0} were not created", Connection.Database);
            return;
        }

        if (!m_failures.IsEmpty)
            throw new UserInformationException(Strings.MySQLRestoreProvider.StepsFailed(string.Join("; ", m_failures)), MySQLEventIds.RestoreFailed);

        // The rows name their columns, so they only load into a table they fit
        if (Options.TablesOnly)
            return;

        // A database without tables has no entry that made the target ready
        await PrepareAsync(cancel).ConfigureAwait(false);

        var required = RequiredEntryNames(m_tables);
        var missing = required.Where(x => !m_loadedTables.ContainsKey(x) && !m_statements.ContainsKey(x)).Select(DisplayNameOf).ToList();
        if (missing.Count > 0)
        {
            if (!Options.AllowMissingTables)
                throw new UserInformationException(Strings.MySQLRestoreProvider.PartialDatabase(required.Count - missing.Count, required.Count, ListNames(missing), MySQLRestoreOptions.AllowMissingTablesOption), MySQLEventIds.RestorePartialDatabase);
            Logging.Log.WriteWarningMessage(LOGTAG, "PartialDatabase", null, "{0}", Strings.MySQLRestoreProvider.PartialDatabaseWarning(ListNames(missing)));
        }

        // A run id that is not known already stopped the restore in PrepareAsync
        if (!Options.AllowMixedVersions && m_entryRunIds.TryGetValue(MySQLSourceProvider.DefinitionsName, out var definitionsRunId))
        {
            var otherDump = m_loadedTables.Keys.Concat(m_statements.Keys)
                .Where(x => m_entryRunIds.GetValueOrDefault(x) != definitionsRunId)
                .Select(DisplayNameOf)
                .Order(StringComparer.Ordinal)
                .ToList();
            if (otherDump.Count > 0)
                throw new UserInformationException(Strings.MySQLRestoreProvider.MixedVersions(ListNames(otherDump), MySQLRestoreOptions.AllowMixedVersionsOption), MySQLEventIds.RestoreMixedVersions);
        }

        // The triggers must not run for the restored rows, and a view can use a function
        try
        {
            foreach (var name in new[] { MySQLSourceProvider.ProgramsName, MySQLSourceProvider.ViewsName })
                if (m_statements.TryGetValue(name, out var statements))
                    await MySQLClientTools.RunScriptAsync(Client, Options.SkipDefiners ? MySQLText.RemoveDefiners(statements) : statements, Connection, cancel).ConfigureAwait(false);
        }
        catch (UserInformationException ex) when (!Options.SkipDefiners && ex.Message.Contains(MissingPrivilegeError, StringComparison.Ordinal))
        {
            throw new UserInformationException(Strings.MySQLRestoreProvider.DefinersNotAllowed(ex.Message, MySQLRestoreOptions.SkipDefinersOption), MySQLEventIds.RestoreFailed, ex);
        }
        catch (UserInformationException ex)
        {
            throw new UserInformationException(Strings.MySQLRestoreProvider.ProgramsNotCreated(ex.Message), MySQLEventIds.RestoreFailed, ex);
        }

        progressCallback?.Invoke(1);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        m_prepareLock.Dispose();
        m_createTableLock.Dispose();
        m_options?.Connection.Dispose();
    }
}
