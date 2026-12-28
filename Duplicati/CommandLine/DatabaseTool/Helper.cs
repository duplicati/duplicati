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
    /// The name of the destination option that names its sync database
    /// </summary>
    private const string SYNC_DATABASE_PATH_OPTION = "sync-database-path";

    /// <summary>
    /// The length of the hash that ends the name of the sync database of an additional destination
    /// </summary>
    private const int SYNC_DATABASE_HASH_LENGTH = 16;

    /// <summary>
    /// Finds the databases that the backups in the server database refer to
    /// </summary>
    /// <param name="serverdb">The path of the server database</param>
    /// <param name="datafolder">The folder that relative paths are resolved from</param>
    /// <param name="result">Receives the full paths of the databases, which do not need to exist. The ones that are found are kept if there is an error.</param>
    /// <exception cref="InvalidDataException">If the settings of a backup could not be read; the message names them. The other settings are read first.</exception>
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

        // A setting that cannot be read does not stop the others from being read
        var problems = new List<string>();

        // An advanced option is stored with the dashes
        await using var optionCmd = con.CreateCommand(@"
            SELECT ""BackupID"", ""Name"", ""Value""
            FROM ""Option""
        ");
        await foreach (var rd in optionCmd.ExecuteReaderEnumerableAsync(CancellationToken.None).ConfigureAwait(false))
        {
            var backupId = rd.ConvertValueToInt64(0);
            var name = rd.ConvertValueToString(1)?.TrimStart('-');
            var value = rd.ConvertValueToString(2);
            if (string.IsNullOrWhiteSpace(value))
                continue;

            try
            {
                if (string.Equals(name, DBPATH_OPTION, StringComparison.OrdinalIgnoreCase))
                    AddConfiguredPath(value, datafolder, result);
                else if (string.Equals(name, REMOTE_SYNC_OPTION, StringComparison.OrdinalIgnoreCase))
                    foreach (var path in GetNamedSyncDatabases(value))
                        AddConfiguredPath(path, datafolder, result);
            }
            catch (Exception ex)
            {
                problems.Add($"the option --{name} of the backup with ID {backupId}: {ex.Message}");
            }
        }

        // The additional destinations of a backup can name their sync databases.
        // A server database from before additional destinations does not have the table.
        await using var tableCmd = con.CreateCommand();
        var hasDestinations = await tableCmd.ExecuteScalarInt64Async(@"
                SELECT COUNT(*)
                FROM sqlite_master
                WHERE type='table' AND name='BackupTargetUrl'
            ", CancellationToken.None)
            .ConfigureAwait(false) == 1;
        if (hasDestinations)
        {
            await using var targetCmd = con.CreateCommand(@"
                SELECT ""BackupID"", ""Options""
                FROM ""BackupTargetUrl""
            ");
            await foreach (var rd in targetCmd.ExecuteReaderEnumerableAsync(CancellationToken.None).ConfigureAwait(false))
            {
                var backupId = rd.ConvertValueToInt64(0);
                var options = rd.ConvertValueToString(1);
                if (string.IsNullOrWhiteSpace(options))
                    continue;

                try
                {
                    if (GetSyncDatabasePath(JsonNode.Parse(options)) is { } path)
                        AddConfiguredPath(path, datafolder, result);
                }
                catch (Exception ex)
                {
                    problems.Add($"the options of an additional destination of the backup with ID {backupId}: {ex.Message}");
                }
            }
        }

        if (problems.Count > 0)
            throw new InvalidDataException($"Could not read {string.Join("; ", problems)}");
    }

    /// <summary>
    /// Adds a database path that is given in an option. The server uses such a path as it is,
    /// so a relative path depends on the folder the server runs in, which is not known here.
    /// It is resolved from the current folder, and also from the data folder if there is a file.
    /// </summary>
    /// <param name="path">The path from the option</param>
    /// <param name="datafolder">The data folder</param>
    /// <param name="result">Receives the full paths</param>
    private static void AddConfiguredPath(string path, string datafolder, ICollection<string> result)
    {
        result.Add(Path.GetFullPath(path));
        if (Path.IsPathRooted(path))
            return;

        var inDataFolder = Path.GetFullPath(DataFolderManager.ResolveDataFolderRelativePath(datafolder, path));
        if (File.Exists(inDataFolder))
            result.Add(inDataFolder);
    }

    /// <summary>
    /// Reads the sync databases that are named in a remote synchronization configuration
    /// </summary>
    /// <param name="config">The configuration, as JSON or as the path of a file with JSON</param>
    /// <returns>The paths of the databases, as they are written</returns>
    private static List<string> GetNamedSyncDatabases(string config)
    {
        var json = config.TrimStart().StartsWith('{') ? config : File.ReadAllText(config);
        var destinations = GetProperty(JsonNode.Parse(json), "destinations") as JsonArray;
        return (destinations ?? [])
            .Select(GetSyncDatabasePath)
            .OfType<string>()
            .ToList();
    }

    /// <summary>
    /// Reads the sync database that the options of a destination name
    /// </summary>
    /// <param name="destination">The options of the destination</param>
    /// <returns>The path as it is written, or <c>null</c> if no database is named</returns>
    private static string? GetSyncDatabasePath(JsonNode? destination)
    {
        var value = GetProperty(destination, SYNC_DATABASE_PATH_OPTION);
        if (value is null)
            return null;

        var path = value.GetValue<string>();
        return string.IsNullOrWhiteSpace(path) ? null : path;
    }

    /// <summary>
    /// Gets a property of a JSON object, without regard to the case of the name
    /// </summary>
    /// <param name="node">The object</param>
    /// <param name="name">The name of the property</param>
    /// <returns>The value, or <c>null</c> if the node is not an object or does not have the property</returns>
    private static JsonNode? GetProperty(JsonNode? node, string name)
        => (node as JsonObject)?.FirstOrDefault(x => string.Equals(x.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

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
                && name.Length == prefix.Length + SYNC_DATABASE_HASH_LENGTH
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
            catch (Exception ex)
            {
                // The databases that were found are still used
                Console.WriteLine($"Warning: Could not find all databases of the server database: {ex.Message}");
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