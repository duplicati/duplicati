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

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Duplicati.Library.Interface;

namespace Duplicati.Library.SourceProvider.Builtin.MySQL;

/// <summary>
/// Locates and runs the client programs of MySQL and MariaDB
/// </summary>
public static class MySQLClientTools
{
    /// <summary>The names of the SQL client program, that of MySQL first</summary>
    public static readonly string[] ClientNames = ["mysql", "mariadb"];
    /// <summary>The names of the dump program, that of MySQL first</summary>
    public static readonly string[] DumpNames = ["mysqldump", "mariadb-dump"];

    /// <summary>The oldest MySQL version that is supported</summary>
    public static readonly Version MinimumMySQLVersion = new(8, 0);
    /// <summary>The oldest MariaDB version that is supported</summary>
    public static readonly Version MinimumMariaDBVersion = new(10, 6);

    /// <summary>
    /// The write timeout of the server, in seconds, below which a dump by the program of MariaDB is
    /// likely to be ended while a backup waits for an upload
    /// </summary>
    public const long ShortWriteTimeout = 600;

    /// <summary>The most text kept from the error output of a program</summary>
    private const int MaxErrorOutput = 8 * 1024;
    /// <summary>The largest row the programs pass on, which is the largest the servers support</summary>
    private const string MaxAllowedPacket = "--max-allowed-packet=1G";
    /// <summary>The variable the programs read the password from</summary>
    private const string PasswordVariable = "MYSQL_PWD";

    /// <summary>
    /// A client program that was found
    /// </summary>
    /// <param name="Path">The path of the program</param>
    /// <param name="IsMariaDB">True for a program of MariaDB, which has other TLS options than that of MySQL</param>
    /// <param name="Version">What the program writes as its version</param>
    public sealed record ClientProgram(string Path, bool IsMariaDB, string Version)
    {
        /// <summary>The name of the program, for messages</summary>
        public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
    }

    /// <summary>
    /// The server a source connects to
    /// </summary>
    /// <param name="FullVersion">The version as the server writes it</param>
    /// <param name="DatabaseSize">The size of the tables and indexes of the database, in bytes</param>
    /// <param name="Encrypted">True when the connection uses TLS</param>
    public sealed record ServerInfo(string FullVersion, long DatabaseSize, bool Encrypted)
    {
        /// <summary>What some MariaDB servers put before their version, for old replication clients</summary>
        private const string ReplicationPrefix = "5.5.5-";

        /// <summary>True for a MariaDB server</summary>
        public bool IsMariaDB => FullVersion.Contains("MariaDB", StringComparison.OrdinalIgnoreCase);

        /// <summary>The major and minor version, or null if the text is not understood</summary>
        public Version? Version
            => Regex.Match(FullVersion.StartsWith(ReplicationPrefix, StringComparison.Ordinal) ? FullVersion.Substring(ReplicationPrefix.Length) : FullVersion, @"^(\d{1,4})\.(\d{1,4})") is { Success: true } match
                ? new Version(int.Parse(match.Groups[1].Value), int.Parse(match.Groups[2].Value))
                : null;

        /// <summary>True when the version is one the provider supports</summary>
        public bool IsSupported => Version is { } version && version >= (IsMariaDB ? MinimumMariaDBVersion : MinimumMySQLVersion);
    }

    /// <summary>
    /// A client program that was started
    /// </summary>
    public interface IRunningProgram : IDisposable
    {
        /// <summary>The name of the program</summary>
        string Name { get; }
        /// <summary>The standard output of the program</summary>
        Stream Output { get; }
        /// <summary>The standard input of the program</summary>
        Stream Input { get; }
        /// <summary>
        /// Waits for the program to end
        /// </summary>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The exit code and what the program wrote as errors</returns>
        Task<(int ExitCode, string ErrorOutput)> WaitForExitAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// A client program that runs as a process
    /// </summary>
    private sealed class RunningProgram : IRunningProgram
    {
        private readonly Process m_process;
        private readonly Task<string> m_errorOutput;

        /// <inheritdoc />
        public string Name { get; }
        /// <inheritdoc />
        public Stream Output => m_process.StandardOutput.BaseStream;
        /// <inheritdoc />
        public Stream Input => m_process.StandardInput.BaseStream;

        public RunningProgram(string name, Process process)
        {
            Name = name;
            m_process = process;
            m_errorOutput = ReadErrorOutputAsync(process.StandardError);
        }

        /// <inheritdoc />
        public async Task<(int ExitCode, string ErrorOutput)> WaitForExitAsync(CancellationToken cancellationToken)
        {
            await m_process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return (m_process.ExitCode, (await m_errorOutput.ConfigureAwait(false)).Trim());
        }

        /// <inheritdoc />
        public void Dispose()
        {
            try
            {
                if (!m_process.HasExited)
                    m_process.Kill(true);
            }
            catch
            {
            }

            m_process.Dispose();
        }
    }

    /// <summary>
    /// Reads the error output of a program, keeping only the last part
    /// </summary>
    private static async Task<string> ReadErrorOutputAsync(StreamReader reader)
    {
        var sb = new StringBuilder();
        var buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
        {
            sb.Append(buffer, 0, read);
            if (sb.Length > MaxErrorOutput)
                sb.Remove(0, sb.Length - MaxErrorOutput);
        }

        return sb.ToString();
    }

    /// <summary>
    /// The folders the client programs are looked for in: the configured folder alone, or else the
    /// search path and then the folders the installers use
    /// </summary>
    private static IReadOnlyList<string> ClientFolders(MySQLOptions options)
    {
        if (options.ClientPath != null)
            return [options.ClientPath];

        var folders = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        if (OperatingSystem.IsWindows())
        {
            // As in "MySQL\MySQL Server 8.4\bin" and "MariaDB 11.8\bin"
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (var (parent, pattern) in new[] { (Path.Combine(programFiles, "MySQL"), "MySQL Server *"), (programFiles, "MariaDB *") })
                if (Directory.Exists(parent))
                    folders.AddRange(Directory.GetDirectories(parent, pattern).OrderDescending(StringComparer.OrdinalIgnoreCase).Select(x => Path.Combine(x, "bin")));
        }
        else if (OperatingSystem.IsMacOS())
        {
            // Homebrew does not link the MySQL client into the search path, and a service has a short search path
            foreach (var prefix in new[] { "/opt/homebrew/opt", "/usr/local/opt" })
                folders.AddRange(new[] { "mysql-client", "mysql", "mariadb" }.Select(x => $"{prefix}/{x}/bin"));
            folders.Add("/usr/local/mysql/bin");
        }

        return folders;
    }

    /// <summary>
    /// Finds a program in a list of folders. The names are tried in order, each in every folder,
    /// so a program that fits the server is preferred wherever it is.
    /// </summary>
    /// <param name="names">The names of the program, the preferred one first</param>
    /// <param name="folders">The folders, in the order they are looked in</param>
    /// <returns>The path of the program, or null</returns>
    public static string? FindProgram(IEnumerable<string> names, IReadOnlyList<string> folders)
        => names
            .SelectMany(name => folders.Select(folder => Path.Combine(folder, OperatingSystem.IsWindows() ? name + ".exe" : name)))
            .FirstOrDefault(File.Exists);

    /// <summary>
    /// Finds a client program and reads which kind it is
    /// </summary>
    /// <param name="names">The names of the program, that of MySQL first</param>
    /// <param name="preferMariaDB">True to prefer the program of MariaDB</param>
    /// <param name="options">The provider options</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The program</returns>
    public static async Task<ClientProgram> LocateAsync(string[] names, bool preferMariaDB, MySQLOptions options, CancellationToken cancellationToken)
    {
        var path = FindProgram(preferMariaDB ? Enumerable.Reverse(names) : names, ClientFolders(options))
            ?? throw new UserInformationException(Strings.MySQLSourceProvider.ToolNotFound(string.Join(", ", names), MySQLOptions.ClientPathOption), MySQLEventIds.ToolNotFound);

        // A program with the name of MySQL is often that of MariaDB, so the name does not tell
        var output = await RunAsync(Path.GetFileNameWithoutExtension(path), new ProcessStartInfo(path) { ArgumentList = { "--version" } }, cancellationToken).ConfigureAwait(false);
        var version = Encoding.UTF8.GetString(output).Trim();
        return new ClientProgram(path, version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase), version);
    }

    /// <summary>
    /// The arguments every program connects with. The option files of the user are not read, so the
    /// result does not depend on them. The password is never an argument.
    /// </summary>
    /// <param name="program">The program</param>
    /// <param name="options">The provider options</param>
    /// <returns>The arguments</returns>
    public static IReadOnlyList<string> BuildConnectionArguments(ClientProgram program, MySQLOptions options)
    {
        var arguments = new List<string>
        {
            // Only has an effect as the first argument
            "--no-defaults",
            // The name localhost would otherwise mean the socket of a server on this machine
            "--protocol=tcp",
            "--host=" + options.Host,
            "--port=" + options.Port,
            "--user=" + options.Username,
            "--default-character-set=utf8mb4",
            MaxAllowedPacket,
        };

        if (program.IsMariaDB)
        {
            arguments.Add(options.SslMode == MySQLOptions.SslModeDisabled ? "--skip-ssl" : "--ssl");
            if (options.SslMode == MySQLOptions.SslModeRequired)
                arguments.Add("--skip-ssl-verify-server-cert");
            else if (options.SslMode != MySQLOptions.SslModeDisabled)
                // MariaDB checks the name in the certificate whenever it checks the certificate
                arguments.Add("--ssl-verify-server-cert");
        }
        else
        {
            arguments.Add("--ssl-mode=" + options.SslMode switch
            {
                MySQLOptions.SslModeDisabled => "DISABLED",
                MySQLOptions.SslModeRequired => "REQUIRED",
                MySQLOptions.SslModeVerifyCa => "VERIFY_CA",
                _ => "VERIFY_IDENTITY"
            });
            // Without TLS the password is encrypted with the key of the server, which has to be asked for
            if (options.SslMode == MySQLOptions.SslModeDisabled)
                arguments.Add("--get-server-public-key");
        }

        if (options.SslCa != null)
            arguments.Add("--ssl-ca=" + options.SslCa);

        return arguments;
    }

    /// <summary>
    /// The arguments every dump has: one consistent snapshot, without comments and without what needs
    /// rights beyond those on the database
    /// </summary>
    private static List<string> BuildDumpArguments(ClientProgram program, MySQLOptions options)
    {
        var arguments = new List<string>(BuildConnectionArguments(program, options))
        {
            "--single-transaction",
            "--skip-comments",
            "--no-tablespaces",
        };

        if (!program.IsMariaDB)
        {
            // The state of the replication belongs to the server, and restoring it needs rights on the server
            arguments.Add("--set-gtid-purged=OFF");
            // Reads a table only MySQL has, so a dump of a MariaDB server would fail
            arguments.Add("--column-statistics=0");
        }

        return arguments;
    }

    private static IEnumerable<string> IgnoreTables(MySQLOptions options, IEnumerable<string> tables)
        => tables.Select(x => $"--ignore-table={options.Database}.{x}");

    /// <summary>
    /// The arguments for the statements that create the tables, without the views
    /// </summary>
    /// <param name="program">The dump program</param>
    /// <param name="options">The provider options</param>
    /// <param name="views">The views of the database</param>
    /// <returns>The arguments</returns>
    public static IReadOnlyList<string> BuildTableDefinitionArguments(ClientProgram program, MySQLOptions options, IEnumerable<string> views)
        => [.. BuildDumpArguments(program, options), "--no-data", "--skip-triggers", .. IgnoreTables(options, views), "--", options.Database];

    /// <summary>
    /// The arguments for the statements that create the triggers, events, functions and procedures
    /// </summary>
    /// <param name="program">The dump program</param>
    /// <param name="options">The provider options</param>
    /// <returns>The arguments</returns>
    public static IReadOnlyList<string> BuildProgramArguments(ClientProgram program, MySQLOptions options)
        => [.. BuildDumpArguments(program, options), "--no-data", "--no-create-info", "--triggers", "--routines", "--events", "--", options.Database];

    /// <summary>
    /// The arguments for the statements that create the views
    /// </summary>
    /// <param name="program">The dump program</param>
    /// <param name="options">The provider options</param>
    /// <param name="views">The views of the database, of which there must be at least one</param>
    /// <returns>The arguments</returns>
    public static IReadOnlyList<string> BuildViewArguments(ClientProgram program, MySQLOptions options, IEnumerable<string> views)
        => [.. BuildDumpArguments(program, options), "--no-data", "--skip-triggers", "--", options.Database, .. views];

    /// <summary>
    /// The arguments for the rows of the tables: one statement for each row, which names its columns,
    /// in the order of the primary key so the rows stay in place from one backup to the next
    /// </summary>
    /// <param name="program">The dump program</param>
    /// <param name="options">The provider options</param>
    /// <param name="tablesLeftOut">The tables whose rows are not read</param>
    /// <returns>The arguments</returns>
    public static IReadOnlyList<string> BuildRowArguments(ClientProgram program, MySQLOptions options, IEnumerable<string> tablesLeftOut)
        =>
        [
            .. BuildDumpArguments(program, options),
            "--no-create-info", "--skip-triggers", "--complete-insert", "--skip-extended-insert", "--hex-blob",
            "--order-by-primary", "--skip-add-locks", "--skip-disable-keys", "--quick",
            .. IgnoreTables(options, tablesLeftOut), "--", options.Database
        ];

    /// <summary>
    /// The arguments for running statements and printing the result, one row on each line with a tab between the columns
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="options">The provider options</param>
    /// <param name="sql">The statements</param>
    /// <returns>The arguments</returns>
    public static IReadOnlyList<string> BuildQueryArguments(ClientProgram client, MySQLOptions options, string sql)
        => [.. BuildConnectionArguments(client, options), "--connect-timeout=30", "--batch", "--skip-column-names", "--database=" + options.Database, "--execute=" + sql];

    /// <summary>
    /// The arguments for running the statements on the standard input, up to the first that fails.
    /// In binary mode the client refuses its own commands, such as the one that runs a program, so
    /// text from a backup is only ever read as statements.
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="options">The provider options</param>
    /// <returns>The arguments</returns>
    public static IReadOnlyList<string> BuildScriptArguments(ClientProgram client, MySQLOptions options)
        => [.. BuildConnectionArguments(client, options), "--connect-timeout=30", "--batch", "--binary-mode", "--database=" + options.Database];

    /// <summary>
    /// Builds the start information for a client program. The password is passed in the environment.
    /// </summary>
    /// <param name="program">The program</param>
    /// <param name="arguments">The arguments</param>
    /// <param name="options">The provider options</param>
    /// <returns>The start information</returns>
    public static ProcessStartInfo BuildStartInfo(ClientProgram program, IEnumerable<string> arguments, MySQLOptions options)
    {
        var psi = new ProcessStartInfo(program.Path);
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        // One that is set for Duplicati itself is not for this server
        psi.Environment.Remove(PasswordVariable);
        if (options.Password != null)
            psi.Environment[PasswordVariable] = options.Password;

        return psi;
    }

    /// <summary>
    /// Starts a program
    /// </summary>
    /// <param name="name">The program name, for messages</param>
    /// <param name="startInfo">The start information</param>
    /// <returns>The running program</returns>
    public static IRunningProgram Start(string name, ProcessStartInfo startInfo)
    {
        startInfo.UseShellExecute = false;
        startInfo.CreateNoWindow = true;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        try
        {
            return new RunningProgram(name, Process.Start(startInfo) ?? throw new InvalidOperationException("No process was started"));
        }
        catch (Exception ex)
        {
            throw new UserInformationException(Strings.MySQLSourceProvider.ToolNotStarted(name, ex.Message), MySQLEventIds.ToolNotStarted, ex);
        }
    }

    /// <summary>
    /// Runs a program to its end and returns what it wrote
    /// </summary>
    private static async Task<byte[]> RunAsync(string name, ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        using var running = Start(name, startInfo);
        running.Input.Close();

        var output = new MemoryStream();
        await running.Output.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
        var (exitCode, errorOutput) = await running.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
            throw new UserInformationException(Strings.MySQLSourceProvider.ToolFailed(name, exitCode, errorOutput), MySQLEventIds.ToolFailed);

        return output.ToArray();
    }

    /// <summary>
    /// Runs a dump that is small enough to keep in memory, such as the statements that create the tables
    /// </summary>
    /// <param name="dump">The dump program</param>
    /// <param name="arguments">The arguments</param>
    /// <param name="options">The provider options</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The statements</returns>
    public static async Task<byte[]> DumpAsync(ClientProgram dump, IEnumerable<string> arguments, MySQLOptions options, CancellationToken cancellationToken)
        => MySQLText.Normalize(await RunAsync(dump.Name, BuildStartInfo(dump, arguments, options), cancellationToken).ConfigureAwait(false), OperatingSystem.IsWindows());

    /// <summary>
    /// Runs statements and returns the rows, each as its columns
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="sql">The statements</param>
    /// <param name="options">The provider options</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The rows</returns>
    public static async Task<IReadOnlyList<string[]>> QueryAsync(ClientProgram client, string sql, MySQLOptions options, CancellationToken cancellationToken)
        => Encoding.UTF8.GetString(await RunAsync(client.Name, BuildStartInfo(client, BuildQueryArguments(client, options, sql), options), cancellationToken).ConfigureAwait(false))
            .Split('\n')
            .Select(x => x.TrimEnd('\r'))
            .Where(x => x.Length > 0)
            .Select(x => x.Split('\t'))
            .ToList();

    /// <summary>
    /// Starts a client that runs the statements on its standard input. What it writes is discarded.
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="options">The provider options</param>
    /// <returns>The running program</returns>
    public static IRunningProgram StartScript(ClientProgram client, MySQLOptions options)
    {
        var running = Start(client.Name, BuildStartInfo(client, BuildScriptArguments(client, options), options));
        // The output is read so the program never waits for room to write it
        _ = running.Output.CopyToAsync(Stream.Null);
        return running;
    }

    /// <summary>
    /// Runs the statements of a script, up to the first that fails
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="script">The statements</param>
    /// <param name="options">The provider options</param>
    /// <param name="cancellationToken">The cancellation token</param>
    public static async Task RunScriptAsync(ClientProgram client, ReadOnlyMemory<byte> script, MySQLOptions options, CancellationToken cancellationToken)
    {
        using var running = StartScript(client, options);
        try
        {
            await running.Input.WriteAsync(script, cancellationToken).ConfigureAwait(false);
            running.Input.Close();
        }
        catch (IOException)
        {
            // The program ended before it read everything, and the exit code and the errors say why
        }

        var (exitCode, errorOutput) = await running.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
            throw new UserInformationException(Strings.MySQLSourceProvider.ToolFailed(client.Name, exitCode, errorOutput), MySQLEventIds.ToolFailed);
    }

    /// <summary>The statements that read the version of the server, the size of the database, and the cipher of the connection</summary>
    private const string ServerInfoQuery =
        "select version(), (select coalesce(sum(data_length + index_length), 0) from information_schema.tables where table_schema = database());"
        + " show session status like 'Ssl_cipher'";

    /// <summary>
    /// Connects to the server and reads its version and the size of the database. Fails if the
    /// server version is not supported, or the connection is not encrypted when it must be.
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="options">The provider options</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The server information</returns>
    public static async Task<ServerInfo> GetServerInfoAsync(ClientProgram client, MySQLOptions options, CancellationToken cancellationToken)
    {
        var info = await ReadServerInfoAsync(client, options, cancellationToken).ConfigureAwait(false);
        if (!info.IsSupported)
            throw new UserInformationException(Strings.MySQLSourceProvider.UnsupportedServerVersion(info.FullVersion, MinimumMySQLVersion.ToString(), MinimumMariaDBVersion.ToString()), MySQLEventIds.UnsupportedServerVersion);
        if (!info.Encrypted && options.SslMode != MySQLOptions.SslModeDisabled)
            throw new UserInformationException(Strings.MySQLSourceProvider.NotEncrypted(MySQLOptions.SslModeOption, MySQLOptions.SslModeDisabled), MySQLEventIds.NotEncrypted);

        return info;
    }

    /// <summary>
    /// Connects to the server and reads its version and the size of the database, whatever they are
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="options">The provider options</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The server information</returns>
    public static async Task<ServerInfo> ReadServerInfoAsync(ClientProgram client, MySQLOptions options, CancellationToken cancellationToken)
        => ParseServerInfo(await QueryAsync(client, ServerInfoQuery, options, cancellationToken).ConfigureAwait(false));

    /// <summary>
    /// Reads the grants of the user
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="options">The provider options</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The grants, as the server writes them</returns>
    public static async Task<IReadOnlyList<string>> ReadGrantsAsync(ClientProgram client, MySQLOptions options, CancellationToken cancellationToken)
        => (await QueryAsync(client, "show grants", options, cancellationToken).ConfigureAwait(false)).Select(x => x[0]).ToList();

    /// <summary>
    /// Reads how long the server waits for a client to take what it sends before it ends the
    /// connection. A new session starts with the value of the server.
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="options">The provider options</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The timeout, in seconds</returns>
    public static async Task<long> ReadWriteTimeoutAsync(ClientProgram client, MySQLOptions options, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(client, "select @@global.net_write_timeout", options, cancellationToken).ConfigureAwait(false);
        return rows.Count == 1 && rows[0].Length == 1 && long.TryParse(rows[0][0], out var seconds) ? seconds : throw UnexpectedAnswer();
    }

    /// <summary>
    /// Reads what the statements for the server information return
    /// </summary>
    /// <param name="rows">The rows of both statements</param>
    /// <returns>The server information</returns>
    public static ServerInfo ParseServerInfo(IReadOnlyList<string[]> rows)
        => rows.Count == 2 && rows[0].Length == 2 && long.TryParse(rows[0][1], out var size) && rows[1].Length == 2
            ? new ServerInfo(rows[0][0], size, rows[1][1].Length > 0)
            : throw UnexpectedAnswer();

    /// <summary>
    /// Reads a name the server wrote in hexadecimal, so it can hold a tab or a line break
    /// </summary>
    private static string ParseName(string hex)
    {
        try
        {
            return Encoding.UTF8.GetString(Convert.FromHexString(hex));
        }
        catch (FormatException)
        {
            throw UnexpectedAnswer();
        }
    }

    /// <summary>
    /// An error for a result that has another shape than the statement asks for
    /// </summary>
    public static UserInformationException UnexpectedAnswer()
        => new(Strings.MySQLSourceProvider.UnexpectedAnswer, MySQLEventIds.UnexpectedAnswer);

    /// <summary>
    /// Lists the tables or the views of the database
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="views">True to list the views, false to list the tables</param>
    /// <param name="options">The provider options</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The names</returns>
    public static async Task<IReadOnlyList<string>> ListTablesAsync(ClientProgram client, bool views, MySQLOptions options, CancellationToken cancellationToken)
        => (await QueryAsync(client,
                "select hex(convert(table_name using utf8mb4)) from information_schema.tables where table_schema = database() and table_type "
                + (views ? "= 'VIEW'" : "not in ('VIEW', 'SEQUENCE')") + " order by table_name",
                options, cancellationToken).ConfigureAwait(false))
            .Select(x => ParseName(x[0]))
            .ToList();

    /// <summary>
    /// Lists the tables that have generated columns
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="options">The provider options</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The names of the tables</returns>
    public static async Task<IReadOnlyList<string>> ListTablesWithGeneratedColumnsAsync(ClientProgram client, MySQLOptions options, CancellationToken cancellationToken)
        => (await QueryAsync(client,
                "select distinct hex(convert(table_name using utf8mb4)) from information_schema.columns where table_schema = database() and generation_expression <> '' order by 1",
                options, cancellationToken).ConfigureAwait(false))
            .Select(x => ParseName(x[0]))
            .ToList();

    /// <summary>
    /// Reads the names and types of the columns of each table
    /// </summary>
    /// <param name="client">The client program</param>
    /// <param name="options">The provider options</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The columns by table name</returns>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyList<(string Name, string Type)>>> ReadColumnsAsync(ClientProgram client, MySQLOptions options, CancellationToken cancellationToken)
        => (await QueryAsync(client,
                "select hex(convert(table_name using utf8mb4)), hex(convert(column_name using utf8mb4)), hex(convert(column_type using utf8mb4))"
                + " from information_schema.columns where table_schema = database() order by table_name, ordinal_position",
                options, cancellationToken).ConfigureAwait(false))
            .Select(x => x.Length == 3 ? x : throw UnexpectedAnswer())
            .GroupBy(x => x[0])
            .ToDictionary(x => ParseName(x.Key), x => (IReadOnlyList<(string, string)>)x.Select(y => (ParseName(y[1]), ParseName(y[2]))).ToList(), StringComparer.Ordinal);
}
