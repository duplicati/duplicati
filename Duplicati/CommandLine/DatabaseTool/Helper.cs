using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database;
using Duplicati.Library.SQLiteHelper;

namespace Duplicati.CommandLine.DatabaseTool;


public enum DatabaseType
{
    Server,
    Backup,
    Sync
}

public static class Helper
{
    /// <summary>
    /// The name of the option that gives a backup another database than the stored one
    /// </summary>
    private const string DBPATH_OPTION = "dbpath";

    /// <summary>
    /// The name of the option with destinations, which can name their sync databases
    /// </summary>
    private const string REMOTE_SYNC_OPTION = "remote-sync-json-config";

    /// <summary>
    /// Finds the databases that the backups in the server database refer to
    /// </summary>
    /// <param name="serverdb">The path of the server database</param>
    /// <param name="datafolder">The folder that relative paths are resolved from</param>
    /// <param name="result">Receives the full paths of the databases, which do not need to exist. The ones that are found before an error are kept.</param>
    public static async Task AddServerReferencedDatabasesAsync(string serverdb, string datafolder, ICollection<string> result)
    {
        await using var con = await SQLiteLoader.LoadConnectionAsync(serverdb)
            .ConfigureAwait(false);
        await using var cmd = con.CreateCommand(@"
            SELECT ""DBPath""
            FROM ""Backup""
        ");
        await foreach (var rd in cmd.ExecuteReaderEnumerableAsync(CancellationToken.None).ConfigureAwait(false))
        {
            var path = rd.ConvertValueToString(0);
            if (!string.IsNullOrEmpty(path))
                result.Add(Path.GetFullPath(DataFolderManager.ResolveDataFolderRelativePath(datafolder, path)));
        }

        // An advanced option is stored with the dashes
        await using var optionCmd = con.CreateCommand(@"
            SELECT ""Name"", ""Value""
            FROM ""Option""
        ");
        await foreach (var rd in optionCmd.ExecuteReaderEnumerableAsync(CancellationToken.None).ConfigureAwait(false))
        {
            var name = rd.ConvertValueToString(0)?.TrimStart('-');
            var value = rd.ConvertValueToString(1);
            if (string.IsNullOrWhiteSpace(value))
                continue;

            if (string.Equals(name, DBPATH_OPTION, StringComparison.OrdinalIgnoreCase))
                result.Add(Path.GetFullPath(value));
            else if (string.Equals(name, REMOTE_SYNC_OPTION, StringComparison.OrdinalIgnoreCase))
                foreach (var path in GetNamedSyncDatabases(value))
                    result.Add(path);
        }
    }

    /// <summary>
    /// Reads the sync databases that are named in a remote synchronization configuration
    /// </summary>
    /// <param name="config">The configuration, as JSON or as the path of a file with JSON</param>
    /// <returns>The full paths of the databases</returns>
    private static List<string> GetNamedSyncDatabases(string config)
    {
        var json = config.TrimStart().StartsWith('{') ? config : File.ReadAllText(config);
        var destinations = JsonNode.Parse(json, new JsonNodeOptions { PropertyNameCaseInsensitive = true })?["destinations"] as JsonArray;
        return (destinations ?? [])
            .Select(x => x?["sync-database-path"]?.GetValue<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => Path.GetFullPath(x!))
            .ToList();
    }

    /// <summary>
    /// Finds the sync databases of the additional destinations of a job. They are not registered
    /// anywhere, but are next to the database of the job and have its name.
    /// </summary>
    /// <param name="jobDatabase">The path of the database of the job, which does not need to exist</param>
    /// <returns>The full paths of the sync databases</returns>
    public static IEnumerable<string> FindSyncDatabasesOfJob(string jobDatabase)
    {
        var full = Path.GetFullPath(jobDatabase);
        var folder = Path.GetDirectoryName(full);
        if (!Directory.Exists(folder))
            return [];

        var prefix = Path.GetFileNameWithoutExtension(full) + "-sync-";
        return Directory.EnumerateFiles(folder, "*.sqlite")
            .Where(x => Path.GetFileNameWithoutExtension(x) is { } name
                && name.StartsWith(prefix, Library.Utility.Utility.ClientFilenameStringComparison)
                && name.Length > prefix.Length
                && name[prefix.Length..].All(char.IsAsciiHexDigit));
    }

    /// <summary>
    /// Creates a backup of the file
    /// </summary>
    /// <param name="path">The path of the file to backup</param>
    public static void CreateFileBackup(string path)
    {
        path = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(path) ?? "";
        var filename = Path.GetFileNameWithoutExtension(path);

        var newname = $"{filename}-{DateTime.Now:yyyyMMddHHmmss}.bak";
        var backup = Path.Combine(dir, newname);
        var retry = 0;
        while (File.Exists(backup))
        {
            if (retry > 100)
                throw new IOException($"Cannot create backup file {backup} - too many retries");

            retry++;
            newname = $"{filename}-{DateTime.Now:yyyyMMddHHmmss}-{retry}.bak";
            backup = Path.Combine(dir, newname);
        }

        File.Copy(path, backup);
    }

    /// <summary>
    /// Find all databases in the data folder
    /// </summary>
    /// <param name="databases">The input databases</param>
    /// <param name="datafolder">The folder to scan</param>
    /// <param name="scanExtra">Whether to scan for extra databases</param>
    /// <returns>A task that when awaited contains the list of databases.</returns>
    public static async Task<string[]> FindAllDatabasesAsync(string[]? databases, string datafolder, bool scanExtra)
    {
        databases ??= [];
        if (databases.Length != 0)
            return databases;

        // No explicit paths given, so we find all databases in the folder
        var serverdb = Path.Combine(datafolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var dbpaths =
            CLIDatabaseLocator.GetAllDatabasePaths()
            .Prepend(serverdb)
            .ToList();

        // Append any database paths from the server database
        if (File.Exists(serverdb))
        {
            try
            {
                await AddServerReferencedDatabasesAsync(serverdb, datafolder, dbpaths).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        dbpaths.AddRange(dbpaths.SelectMany(FindSyncDatabasesOfJob).ToList());

        if (scanExtra)
            dbpaths.AddRange(
                Directory.EnumerateFiles(datafolder, "*.sqlite", SearchOption.AllDirectories)
                .Where(x => CLIDatabaseLocator.IsRandomlyGeneratedName(x))
                .Select(x => Path.GetFullPath(x)));

        return dbpaths
            .Where(x => File.Exists(x))
            .Distinct()
            .ToArray();
    }

    /// <summary>
    /// Examines the database and returns the version and whether it is a server database
    /// </summary>
    /// <param name="db">The path to the database</param>
    /// <returns>A task that when awaited contains a tuple with the version and whether it is a server database</returns>
    public static async Task<(int Version, DatabaseType)> ExamineDatabaseAsync(string db)
    {
        await using var con = await SQLiteLoader.LoadConnectionAsync(db)
            .ConfigureAwait(false);
        await using var cmd = con.CreateCommand();

        var isserverdb = await cmd.ExecuteScalarInt64Async(@"
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE
                    type='table'
                    AND (name='Backup' OR name='Schedule')
            ", CancellationToken.None)
            .ConfigureAwait(false) == 2;

        bool issyncdb = false;
        if (!isserverdb)
        {
            var remoteInventoryCount = await cmd.ExecuteScalarInt64Async(@"
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE type='table' AND name='RemoteInventory'
            ", CancellationToken.None).ConfigureAwait(false);

            var remoteVolumeCount = await cmd.ExecuteScalarInt64Async(@"
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE type='table' AND name='Remotevolume'
            ", CancellationToken.None).ConfigureAwait(false);

            issyncdb = remoteInventoryCount == 1 && remoteVolumeCount == 0;
        }

        var version = (int)await cmd.ExecuteScalarInt64Async(@"
                SELECT MAX(Version)
                FROM Version
            ", CancellationToken.None)
            .ConfigureAwait(false);

        var type = isserverdb ? DatabaseType.Server : issyncdb ? DatabaseType.Sync : DatabaseType.Backup;
        return (version, type);
    }

    /// <summary>
    /// Prints the data reader to the console
    /// </summary>
    /// <param name="reader">The data reader to print</param>
    /// <param name="useJson">Whether to use JSON or not</param>
    public static void Print(this IDataReader reader, bool useJson)
    {
        if (useJson)
            PrintJson(reader);
        else
            PrintReader(reader);
    }

    /// <summary>
    /// Prints the data reader to the console in JSON format
    /// </summary>
    /// <param name="reader">The data reader to print</param>
    public static void PrintJson(this IDataReader reader)
    {
        using var writer = new Utf8JsonWriter(Console.OpenStandardOutput(), new JsonWriterOptions { Indented = true });

        writer.WriteStartArray();

        // Write the header row
        writer.WriteStartArray();
        for (int i = 0; i < reader.FieldCount; i++)
            writer.WriteStringValue(reader.GetName(i));
        writer.WriteEndArray();

        // Write each data row
        while (reader.Read())
        {
            writer.WriteStartArray();
            for (int i = 0; i < reader.FieldCount; i++)
            {
                var value = reader.GetValue(i);
                if (value == DBNull.Value)
                    writer.WriteNullValue();
                else if (value is string s)
                    writer.WriteStringValue(s);
                else if (value is int i32)
                    writer.WriteNumberValue(i32);
                else if (value is long i64)
                    writer.WriteNumberValue(i64);
                else if (value is double d)
                    writer.WriteNumberValue(d);
                else if (value is float f)
                    writer.WriteNumberValue(f);
                else if (value is bool b)
                    writer.WriteBooleanValue(b);
                else if (value is DateTime dt)
                    writer.WriteStringValue(dt); // ISO 8601 format
                else
                    writer.WriteStringValue(value.ToString()); // Fallback
            }
            writer.WriteEndArray();
        }

        writer.WriteEndArray();
        writer.Flush();
    }

    /// <summary>
    /// Prints the data reader to the console in a tabular format
    /// </summary>
    /// <param name="reader">The data reader to print</param>
    public static void PrintReader(this IDataReader reader)
    {
        // Print the header row
        for (int i = 0; i < reader.FieldCount; i++)
            Console.Write($"{reader.GetName(i)}\t");
        Console.WriteLine();

        // Print each data row
        while (reader.Read())
        {
            for (int i = 0; i < reader.FieldCount; i++)
            {
                var value = reader.GetValue(i);
                if (value == DBNull.Value)
                    Console.Write("<null>\t");
                else
                    Console.Write($"{value}\t");
            }
            Console.WriteLine();
        }
    }
}