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

using System.Text;
using System.Text.Json;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.Builtin.PostgreSQL;
using static Duplicati.Library.SourceProvider.Builtin.PostgreSQL.PostgreSQLWebModule;

namespace Duplicati.Library.SourceProvider.Builtin.MySQL;

/// <summary>
/// The checks a user interface can run against a MySQL or MariaDB database before it is backed up or
/// restored to: whether the user can do what is needed, and how much the database holds. The options,
/// the operations and the answers are those of <see cref="PostgreSQLWebModule"/>, so both are read alike.
/// </summary>
public sealed class MySQLWebModule : IWebModule
{
    /// <summary>The check that the program that makes the dump is there and fits the server</summary>
    public const string DumpProgramCheck = "dumpProgram";
    /// <summary>The check that the user can read the statements that create the objects of the database</summary>
    public const string DefinitionsCheck = "definitions";
    /// <summary>The check that no table is hidden from the user</summary>
    public const string HiddenTablesCheck = "hiddenTables";
    /// <summary>The check that the triggers are not hidden from the user</summary>
    public const string TriggersCheck = "triggers";
    /// <summary>The check that the functions and procedures are not hidden from the user</summary>
    public const string RoutinesCheck = "routines";

    /// <summary>
    /// What the checks read from a database
    /// </summary>
    public interface IDatabase
    {
        /// <summary>Connects and reads the version of the server, the size of the database and if the connection is encrypted</summary>
        Task<MySQLClientTools.ServerInfo> ReadServerInfoAsync(CancellationToken cancellationToken);
        /// <summary>Lists the tables or the views the user can see</summary>
        Task<IReadOnlyList<string>> ListTablesAsync(bool views, CancellationToken cancellationToken);
        /// <summary>Lists the tables that have generated columns</summary>
        Task<IReadOnlyList<string>> ListTablesWithGeneratedColumnsAsync(CancellationToken cancellationToken);
        /// <summary>Reads the grants of the user, as the server writes them</summary>
        Task<IReadOnlyList<string>> ReadGrantsAsync(CancellationToken cancellationToken);
        /// <summary>Selects from each table without reading a row, and fails at the first the user cannot read</summary>
        Task ProbeTablesAsync(IReadOnlyList<string> tables, CancellationToken cancellationToken);
        /// <summary>Finds the program that makes the dump</summary>
        Task<MySQLClientTools.ClientProgram> LocateDumpAsync(bool preferMariaDB, CancellationToken cancellationToken);
        /// <summary>Makes the parts of the dump that hold no rows, as a backup does</summary>
        Task DumpDefinitionsAsync(MySQLClientTools.ClientProgram dump, IReadOnlyList<string> views, CancellationToken cancellationToken);
    }

    /// <summary>
    /// A database that is read with the client programs
    /// </summary>
    private sealed class ClientDatabase(MySQLOptions options) : IDatabase
    {
        private MySQLClientTools.ClientProgram? m_client;

        private async Task<MySQLClientTools.ClientProgram> ClientAsync(CancellationToken cancellationToken)
            => m_client ??= await MySQLClientTools.LocateAsync(MySQLClientTools.ClientNames, false, options, cancellationToken).ConfigureAwait(false);

        /// <inheritdoc />
        public async Task<MySQLClientTools.ServerInfo> ReadServerInfoAsync(CancellationToken cancellationToken)
            => await MySQLClientTools.ReadServerInfoAsync(await ClientAsync(cancellationToken).ConfigureAwait(false), options, cancellationToken).ConfigureAwait(false);

        /// <inheritdoc />
        public async Task<IReadOnlyList<string>> ListTablesAsync(bool views, CancellationToken cancellationToken)
            => await MySQLClientTools.ListTablesAsync(await ClientAsync(cancellationToken).ConfigureAwait(false), views, options, cancellationToken).ConfigureAwait(false);

        /// <inheritdoc />
        public async Task<IReadOnlyList<string>> ListTablesWithGeneratedColumnsAsync(CancellationToken cancellationToken)
            => await MySQLClientTools.ListTablesWithGeneratedColumnsAsync(await ClientAsync(cancellationToken).ConfigureAwait(false), options, cancellationToken).ConfigureAwait(false);

        /// <inheritdoc />
        public async Task<IReadOnlyList<string>> ReadGrantsAsync(CancellationToken cancellationToken)
            => await MySQLClientTools.ReadGrantsAsync(await ClientAsync(cancellationToken).ConfigureAwait(false), options, cancellationToken).ConfigureAwait(false);

        /// <inheritdoc />
        public async Task ProbeTablesAsync(IReadOnlyList<string> tables, CancellationToken cancellationToken)
            => await MySQLClientTools.RunScriptAsync(
                await ClientAsync(cancellationToken).ConfigureAwait(false),
                Encoding.UTF8.GetBytes(string.Concat(tables.Select(x => $"SELECT * FROM {MySQLText.QuoteIdentifier(x)} LIMIT 0;\n"))),
                options, cancellationToken).ConfigureAwait(false);

        /// <inheritdoc />
        public Task<MySQLClientTools.ClientProgram> LocateDumpAsync(bool preferMariaDB, CancellationToken cancellationToken)
            => MySQLClientTools.LocateAsync(MySQLClientTools.DumpNames, preferMariaDB, options, cancellationToken);

        /// <inheritdoc />
        public async Task DumpDefinitionsAsync(MySQLClientTools.ClientProgram dump, IReadOnlyList<string> views, CancellationToken cancellationToken)
        {
            await MySQLClientTools.DumpAsync(dump, MySQLClientTools.BuildTableDefinitionArguments(dump, options, views), options, cancellationToken).ConfigureAwait(false);
            await MySQLClientTools.DumpAsync(dump, MySQLClientTools.BuildProgramArguments(dump, options), options, cancellationToken).ConfigureAwait(false);
            // Without the names of the views the program would dump every table
            if (views.Count > 0)
                await MySQLClientTools.DumpAsync(dump, MySQLClientTools.BuildViewArguments(dump, options, views), options, cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly Func<MySQLOptions, IDatabase> m_open;

    /// <summary>
    /// Creates the module, which reads the database with the client programs
    /// </summary>
    public MySQLWebModule()
        : this(options => new ClientDatabase(options))
    {
    }

    /// <summary>
    /// Creates the module with what reads the database, so the checks can be tested without a server
    /// </summary>
    /// <param name="open">Gives the database the options name</param>
    public MySQLWebModule(Func<MySQLOptions, IDatabase> open)
    {
        m_open = open;
    }

    /// <inheritdoc />
    public string Key => MySQLOptions.Scheme;
    /// <inheritdoc />
    public string DisplayName => Strings.MySQLWebModule.DisplayName;
    /// <inheritdoc />
    public string Description => Strings.MySQLWebModule.Description;

    /// <inheritdoc />
    public IList<ICommandLineArgument> SupportedCommands =>
    [
        new CommandLineArgument(OperationOption, CommandLineArgument.ArgumentType.Enumeration, Strings.PostgreSQLWebModule.OperationShort, Strings.MySQLWebModule.OperationLong, CheckPermissionsOperation, [], Operations),
        new CommandLineArgument(UrlOption, CommandLineArgument.ArgumentType.String, Strings.PostgreSQLWebModule.UrlShort, Strings.PostgreSQLWebModule.UrlLong),
        new CommandLineArgument(PurposeOption, CommandLineArgument.ArgumentType.String, Strings.PostgreSQLWebModule.PurposeShort, Strings.PostgreSQLWebModule.PurposeLong),
        new CommandLineArgument(RequireEncryptionOption, CommandLineArgument.ArgumentType.Boolean, Strings.PostgreSQLWebModule.RequireEncryptionShort, Strings.PostgreSQLWebModule.RequireEncryptionLong, "false"),
    ];

    /// <inheritdoc />
    public IDictionary<string, IDictionary<string, string?>> GetLookups()
        => new Dictionary<string, IDictionary<string, string?>>();

    /// <inheritdoc />
    public async Task<IDictionary<string, string?>> Execute(IDictionary<string, string?> options, CancellationToken cancellationToken)
    {
        options.TryGetValue(OperationOption, out var operation);
        options.TryGetValue(UrlOption, out var url);
        if (string.IsNullOrWhiteSpace(url))
            throw new UserInformationException(Strings.PostgreSQLWebModule.MissingUrl, MySQLEventIds.MissingOption);
        if (!url.StartsWith(MySQLOptions.Scheme + "://", StringComparison.OrdinalIgnoreCase))
            throw new UserInformationException(Strings.PostgreSQLWebModule.NotADatabaseUrl(MySQLOptions.Scheme), MySQLEventIds.InvalidOption);

        // The database is named by the options of the URL alone, as it is for a backup
        var connection = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var query = new Library.Utility.RelaxedUri(url).QueryParameters;
        foreach (var key in query.AllKeys)
            if (key != null)
                connection[key] = query[key];

        using var parsed = MySQLOptions.Parse(connection);
        var database = m_open(parsed);

        if (string.Equals(operation, CountItemsOperation, StringComparison.OrdinalIgnoreCase))
            return new Dictionary<string, string?>
            {
                [CountsResultKey] = JsonSerializer.Serialize(await CountItemsAsync(database, cancellationToken).ConfigureAwait(false))
            };

        if (string.Equals(operation, CheckPermissionsOperation, StringComparison.OrdinalIgnoreCase))
        {
            // Without TLS a backup or a restore stops, unless the options turn TLS off
            var requireEncryption = parsed.SslMode != MySQLOptions.SslModeDisabled || Library.Utility.Utility.ParseBoolOption(options.AsReadOnly()!, RequireEncryptionOption);
            var forRestore = options.TryGetValue(PurposeOption, out var purpose) && string.Equals(purpose, RestorePurpose, StringComparison.OrdinalIgnoreCase);

            var checks = forRestore
                ? await CheckRestoreTargetAsync(database, parsed, requireEncryption, cancellationToken).ConfigureAwait(false)
                : await CheckPermissionsAsync(database, parsed, requireEncryption, cancellationToken).ConfigureAwait(false);

            return new Dictionary<string, string?> { [PermissionsResultKey] = JsonSerializer.Serialize(checks) };
        }

        throw new UserInformationException(Strings.PostgreSQLWebModule.UnsupportedOperation(operation ?? string.Empty), MySQLEventIds.InvalidOption);
    }

    /// <summary>
    /// Checks a database as the source of a backup. A connection that fails throws with what the
    /// client wrote, as nothing else can be checked.
    /// </summary>
    private static async Task<IReadOnlyList<PermissionStatus>> CheckPermissionsAsync(IDatabase database, MySQLOptions source, bool requireEncryption, CancellationToken cancellationToken)
    {
        static PermissionStatus Check(string name, bool required, bool passed, string description)
            => new(name, description, required, false, passed);

        var server = await database.ReadServerInfoAsync(cancellationToken).ConfigureAwait(false);
        var tables = await database.ListTablesAsync(false, cancellationToken).ConfigureAwait(false);
        var views = await database.ListTablesAsync(true, cancellationToken).ConfigureAwait(false);
        var grants = await database.ReadGrantsAsync(cancellationToken).ConfigureAwait(false);

        var checks = new List<PermissionStatus>
        {
            Check(ConnectionCheck, true, true, Strings.PostgreSQLWebModule.Connected(source.Database, source.Host, source.Port, source.Username)),
            Check(TlsCheck, requireEncryption, server.Encrypted, server.Encrypted ? Strings.PostgreSQLWebModule.Encrypted : Strings.PostgreSQLWebModule.NotEncrypted),
            Check(ServerVersionCheck, true, server.IsSupported, DescribeVersion(server)),
        };

        MySQLClientTools.ClientProgram? dump = null;
        try
        {
            dump = await database.LocateDumpAsync(server.IsMariaDB, cancellationToken).ConfigureAwait(false);
        }
        catch (UserInformationException ex)
        {
            checks.Add(Check(DumpProgramCheck, true, false, ex.Message));
        }

        if (dump != null)
        {
            // The program of MariaDB writes values for generated columns, which MySQL refuses, so the backup stops
            var generated = dump.IsMariaDB && !server.IsMariaDB
                ? await database.ListTablesWithGeneratedColumnsAsync(cancellationToken).ConfigureAwait(false)
                : [];

            if (generated.Count > 0)
                checks.Add(Check(DumpProgramCheck, true, false, Strings.MySQLSourceProvider.GeneratedColumns(ListNames(generated), MySQLOptions.ClientPathOption)));
            else
                checks.Add(Check(DumpProgramCheck, false, dump.IsMariaDB == server.IsMariaDB, dump.IsMariaDB == server.IsMariaDB
                    ? Strings.MySQLWebModule.DumpProgram(dump.Version)
                    : Strings.MySQLWebModule.OtherDumpProgram(dump.Version)));
        }

        checks.Add(await TryAsync(TableAccessCheck, Strings.MySQLWebModule.TablesReadable(tables.Count), Strings.MySQLWebModule.TablesNotReadable,
            () => database.ProbeTablesAsync(tables, cancellationToken)).ConfigureAwait(false));

        if (dump != null)
            checks.Add(await TryAsync(DefinitionsCheck, Strings.MySQLWebModule.DefinitionsReadable, Strings.MySQLWebModule.DefinitionsNotReadable,
                () => database.DumpDefinitionsAsync(dump, views, cancellationToken)).ConfigureAwait(false));

        // The server does not tell about what it hides, so these only say what the grants include
        var seesTables = grants.Any(x => MySQLSourceProvider.GrantsPrivilege(x, source.Database, "SELECT"));
        var seesTriggers = grants.Any(x => MySQLSourceProvider.GrantsTriggers(x, source.Database));
        var seesRoutines = grants.Any(x => MySQLSourceProvider.GrantsRoutines(x, source.Database));
        var isAdministrator = grants.Any(MySQLSourceProvider.GrantsEverything);
        checks.Add(Check(HiddenTablesCheck, false, seesTables, seesTables ? Strings.MySQLWebModule.TablesVisible : Strings.MySQLWebModule.TablesMayBeHidden));
        checks.Add(Check(TriggersCheck, false, seesTriggers, seesTriggers ? Strings.MySQLWebModule.TriggersVisible : Strings.MySQLWebModule.TriggersMayBeHidden));
        checks.Add(Check(RoutinesCheck, false, seesRoutines, seesRoutines ? Strings.MySQLWebModule.RoutinesVisible : Strings.MySQLWebModule.RoutinesMayBeHidden));
        checks.Add(Check(SuperuserCheck, false, !isAdministrator, isAdministrator ? Strings.MySQLWebModule.Administrator : Strings.MySQLWebModule.NotAdministrator));

        return checks;
    }

    /// <summary>
    /// Checks a database as the target of a restore. A connection that fails throws with what the
    /// client wrote. What a restore needs depends on what is restored: a whole database creates its
    /// objects, and tables are only loaded into, so what the user may do and what the database holds
    /// are reported, not required.
    /// </summary>
    private static async Task<IReadOnlyList<PermissionStatus>> CheckRestoreTargetAsync(IDatabase database, MySQLOptions target, bool requireEncryption, CancellationToken cancellationToken)
    {
        static PermissionStatus Check(string name, bool required, bool passed, string description)
            => new(name, description, false, required, passed);

        var server = await database.ReadServerInfoAsync(cancellationToken).ConfigureAwait(false);
        // A restore of the whole database also stops for views
        var tables = (await database.ListTablesAsync(false, cancellationToken).ConfigureAwait(false)).Count
            + (await database.ListTablesAsync(true, cancellationToken).ConfigureAwait(false)).Count;
        var grants = await database.ReadGrantsAsync(cancellationToken).ConfigureAwait(false);
        var canCreate = grants.Any(x => MySQLSourceProvider.GrantsPrivilege(x, target.Database, "CREATE"));

        return
        [
            Check(ConnectionCheck, true, true, Strings.PostgreSQLWebModule.Connected(target.Database, target.Host, target.Port, target.Username)),
            Check(TlsCheck, requireEncryption, server.Encrypted, server.Encrypted ? Strings.PostgreSQLWebModule.Encrypted : Strings.PostgreSQLWebModule.NotEncrypted),
            Check(ServerVersionCheck, true, server.IsSupported, DescribeVersion(server)),
            Check(CreateObjectsCheck, false, canCreate, canCreate ? Strings.MySQLWebModule.CanCreate : Strings.MySQLWebModule.CannotCreate),
            Check(ExistingTablesCheck, false, tables == 0, tables == 0 ? Strings.MySQLWebModule.NoTables : Strings.MySQLWebModule.HasTables(tables))
        ];
    }

    /// <summary>
    /// Counts the tables and reads the size of the database
    /// </summary>
    private static async Task<CountResult> CountItemsAsync(IDatabase database, CancellationToken cancellationToken)
    {
        var server = await database.ReadServerInfoAsync(cancellationToken).ConfigureAwait(false);
        var tables = await database.ListTablesAsync(false, cancellationToken).ConfigureAwait(false);
        return new CountResult(new TableCounts(tables.Count), new DatabaseCounts(server.DatabaseSize));
    }

    /// <summary>
    /// Does what a backup does, and reports what the program wrote when it fails
    /// </summary>
    private static async Task<PermissionStatus> TryAsync(string name, string passed, Func<string, string> failed, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            return new PermissionStatus(name, passed, true, false, true);
        }
        catch (UserInformationException ex)
        {
            return new PermissionStatus(name, failed(ErrorOf(ex.Message)), true, false, false);
        }
    }

    /// <summary>
    /// The error of the server alone, where the client wrote the statement that failed before it
    /// </summary>
    private static string ErrorOf(string message)
        => message.Split('\n', StringSplitOptions.TrimEntries).LastOrDefault(x => x.StartsWith("ERROR ", StringComparison.Ordinal)) ?? message;

    private static string DescribeVersion(MySQLClientTools.ServerInfo server)
        => server.IsSupported
            ? Strings.MySQLWebModule.ServerVersion(server.FullVersion)
            : Strings.MySQLSourceProvider.UnsupportedServerVersion(server.FullVersion, MySQLClientTools.MinimumMySQLVersion.ToString(), MySQLClientTools.MinimumMariaDBVersion.ToString());

    private static string ListNames(IReadOnlyList<string> names)
    {
        var text = string.Join(", ", names.Take(MaxNamesListed));
        return names.Count > MaxNamesListed ? Strings.PostgreSQLWebModule.NamesAndMore(text, names.Count - MaxNamesListed) : text;
    }
}
