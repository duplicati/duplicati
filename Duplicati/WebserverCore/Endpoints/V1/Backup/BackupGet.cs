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
using System.Text.Json;
using System.Text.Json.Serialization;
using Duplicati.Library.Interface;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Exceptions;
using Duplicati.WebserverCore.Services;
using Microsoft.AspNetCore.Mvc;
using Duplicati.WebserverCore.Middlewares;

namespace Duplicati.WebserverCore.Endpoints.V1.Backup;

public class BackupGet : IEndpointV1
{
    public record GetBackupResultDto(Dto.ScheduleDto? Schedule, Dto.BackupDto Backup, Dictionary<string, string> DisplayNames);

    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/backup/{id}", ([FromServices] Connection connection, [FromServices] RestrictedAccess access, [FromRoute] string id)
            => ExecuteGet(connection, access, GetBackup(connection, id)))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);

        group.MapGet("/backup/{id}/files", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id, [FromQuery] string? filter, [FromQuery] string? time, [FromQuery(Name = "all-versions")] bool? allVersions, [FromQuery(Name = "prefix-only")] bool? prefixOnly, [FromQuery(Name = "folder-contents")] bool? folderContents, [FromQuery(Name = "missing-only")] bool? missingOnly)
            => ExecuteGetFilesAsync(queueRunnerService, GetBackup(connection, id), filter, time, allVersions ?? false, prefixOnly ?? false, folderContents ?? false, missingOnly ?? false, new Dictionary<string, string>()))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);

        group.MapGet("/backup/{id}/log", ([FromServices] Connection connection, [FromServices] IDatabaseLockTracker databaseLockTracker, [FromRoute] string id, [FromQuery] long? offset, [FromQuery] long? pagesize)
            => ExecuteGetLog(connection, databaseLockTracker, GetBackup(connection, id), offset, pagesize ?? 100))
            .RequireAuthorization();

        group.MapGet("/backup/{id}/combined-log", ([FromServices] Connection connection, [FromServices] IDatabaseLockTracker databaseLockTracker, [FromRoute] string id, [FromQuery] long? offset, [FromQuery] long? pagesize)
            => ExecuteGetCombinedLog(connection, databaseLockTracker, GetBackup(connection, id), offset, pagesize ?? 100))
            .RequireAuthorization();

        group.MapGet("/backup/{id}/remotelog",([FromServices] Connection connection, [FromServices] IDatabaseLockTracker databaseLockTracker, [FromRoute] string id, [FromQuery] long? offset, [FromQuery] long? pagesize)
            => ExecuteGetRemotelog(connection, databaseLockTracker, GetBackup(connection, id), offset, pagesize ?? 100))
            .RequireAuthorization();

        group.MapGet("/backup/{id}/filesets", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id, [FromQuery(Name = "include-metadata")] bool? includeMetadata, [FromQuery(Name = "from-remote-only")] bool? fromRemoteOnly)
            => ExecuteGetFilesetsAsync(queueRunnerService, GetBackup(connection, id), includeMetadata ?? false, fromRemoteOnly ?? false))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);

        group.MapGet("/backup/{id}/export-argsonly", ([FromServices] Connection connection, [FromRoute] string id, [FromQuery(Name = "export-passwords")] bool? exportPasswords, [FromQuery] string? passphrase)
            => ExecuteGetExportArgsOnly(connection, GetBackup(connection, id), exportPasswords ?? false))
            .RequireAuthorization();

        group.MapGet("/backup/{id}/export-cmdline", ([FromServices] Connection connection, [FromRoute] string id, [FromQuery(Name = "export-passwords")] bool? exportPasswords, [FromQuery] string? passphrase)
            => ExecuteGetExportCmdline(connection, GetBackup(connection, id), exportPasswords ?? false))
            .RequireAuthorization();

        // The passphrase is in the request body, so it is not part of the address
        group.MapPost("/backup/{id}/export", async ([FromServices] Connection connection, [FromServices] IHttpContextAccessor httpContextAccessor, [FromRoute] string id, [FromBody] Dto.ExportBackupInputDto input, CancellationToken ct)
            => await WriteExportAsync(connection, httpContextAccessor.HttpContext!.Response, id, input.ExportPasswords ?? false, input.Passphrase, ct).ConfigureAwait(false))
            .RequireAuthorization();

        group.MapGet("/backup/{id}/isdbusedelsewhere", ([FromServices] Connection connection, [FromRoute] string id)
            => ExecuteGetIsdbUsedElsewhere(GetBackup(connection, id)))
            .RequireAuthorization();

        group.MapGet("/backup/{id}/isactive", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id)
            => ExecuteGetIsActive(queueRunnerService, GetBackup(connection, id)))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Read);
    }

    private static IBackup GetBackup(Connection connection, string id)
        => connection.GetBackup(id) ?? throw new NotFoundException("Backup not found");

    /// <summary>
    /// Writes the exported backup configuration to the response as a file
    /// </summary>
    private static async Task WriteExportAsync(Connection connection, HttpResponse response, string id, bool exportPasswords, string? passphrase, CancellationToken ct)
    {
        var (data, filename) = ExecuteGetExport(connection, GetBackup(connection, id), exportPasswords, passphrase);

        response.ContentLength = data.Length;
        response.ContentType = "application/octet-stream";
        response.Headers.Append("Content-Disposition", $"attachment; filename={filename}");
        await response.Body.WriteAsync(data, ct).ConfigureAwait(false);
    }

    private static GetBackupResultDto ExecuteGet(Connection connection, RestrictedAccess access, IBackup bk)
    {
        var scheduleId = connection.GetScheduleIDsFromTags(new string[] { "ID=" + bk.ID });
        var schedule = scheduleId.Any() ? connection.GetSchedule(scheduleId.First()) : null;
        bk.MaskSensitiveInformation();
        var sourcenames = SpecialFolders.GetSourceNames(bk);

        return new GetBackupResultDto(
            schedule == null ? null : new Dto.ScheduleDto()
            {
                ID = schedule.ID,
                Tags = schedule.Tags,
                Time = schedule.Time,
                Repeat = schedule.Repeat,
                LastRun = schedule.LastRun,
                Rule = schedule.Rule,
                AllowedDays = schedule.AllowedDays
            },
            access.Redact(new Dto.BackupDto()
            {
                ID = bk.ID!, // A stored backup has an ID
                ExternalID = bk.ExternalID,
                Name = bk.Name,
                Sources = bk.Sources,
                Settings = bk.Settings?.Select(x => new Dto.SettingDto()
                {
                    Name = x.Name,
                    Value = x.Value,
                    Filter = x.Filter,
                    Argument = x.Argument
                }).ToArray(),
                Filters = bk.Filters?.Select(x => new Dto.FilterDto()
                {
                    Order = x.Order,
                    Include = x.Include,
                    Expression = x.Expression
                }).ToArray(),
                Metadata = bk.Metadata,
                Description = bk.Description,
                Tags = bk.Tags,
                TargetURL = bk.TargetURL,
                ConnectionStringID = bk.ConnectionStringID,
                OperationType = bk.OperationType,
                Enabled = bk.Enabled,
                RunAfterBackupID = bk.RunAfterBackupID,
                RunAfterCondition = bk.RunAfterCondition,
                DBPath = bk.DBPath,
                DBPathExists = File.Exists(bk.DBPath),
                IsTemporary = bk.IsTemporary,
                IsUnencryptedOrPassphraseStored = false,
                AdditionalTargetURLs = bk.AdditionalTargetURLs?.Select(x => new Dto.TargetUrlDto
                {
                    UrlKey = x.TargetUrlKey,
                    TargetUrl = x.TargetUrl,
                    Mode = x.Mode,
                    Interval = x.Interval,
                    ConnectionStringID = x.ConnectionStringID,
                    Options = x.Options,
                }).ToArray() ?? Array.Empty<Dto.TargetUrlDto>(),
            }),
            sourcenames
        );
    }

    private static async Task<Dictionary<string, object>> SearchFilesAsync(IQueueRunnerService queueRunnerService, IBackup backup, string? filter, string? timestring, bool allVersions, bool prefixOnly, bool folderContents, bool missingOnly, Dictionary<string, string> extraValues)
    {
        if (string.IsNullOrWhiteSpace(timestring) && !allVersions)
            throw new BadRequestException("Invalid or missing time");

        var time = new DateTime();
        if (!allVersions)
            time = Library.Utility.Timeparser.ParseTimeInterval(timestring, DateTime.Now);

        var r = await queueRunnerService.RunImmediatelyAsync(Runner.CreateListTask(backup, filter == null ? null : [filter], prefixOnly, allVersions, folderContents, time, missingOnly)).ConfigureAwait(false) as IListResults;
        if (r == null)
            throw new ServerErrorException("No result from list operation");

        var result = new Dictionary<string, object>();

        foreach (var k in extraValues)
            result[k.Key] = k.Value;

        result["Filesets"] = r.Filesets;
        result["Files"] = r.Files
            // Group directories first - support either directory separator here as we may be restoring data from an alternate platform
            .OrderByDescending(f => (f.Path.StartsWith('/') && f.Path.EndsWith('/')) || (!f.Path.StartsWith('/') && f.Path.EndsWith('\\')))
            // Sort both groups (directories and files) alphabetically
            .ThenBy(f => f.Path);

        return result;
    }

    private static async Task<Dictionary<string, object>> ExecuteGetFilesAsync(IQueueRunnerService queueRunnerService, IBackup bk, string? filter, string? timestring, bool allVersions, bool prefixOnly, bool folderContents, bool missingOnly, Dictionary<string, string> extraValues)
        => await SearchFilesAsync(queueRunnerService, bk, filter, timestring, allVersions, prefixOnly, folderContents, missingOnly, extraValues).ConfigureAwait(false);

    private static async Task<List<Dictionary<string, object>>> ExecuteGetLog(Connection connection, IDatabaseLockTracker databaseLockTracker, IBackup bk, long? offset, long pagesize)
    {
        // Both the backup and the sync database have a LogData table with the result of each run.
        // Use the effective database path (honoring a "--dbpath" advanced option) so that the log is
        // read from the same database the backup actually uses (see issue #1698).
        var dbpath = Runner.GetEffectiveDBPath(bk);
        if (!File.Exists(dbpath))
            return new List<Dictionary<string, object>>();

        var dbLock = databaseLockTracker.TryAcquire(dbpath)
            ?? throw new DatabaseLockedException(dbpath);

        try
        {
            using (var con = Library.SQLiteHelper.SQLiteLoader.LoadConnection(dbpath))
            using (var cmd = con.CreateCommand())
            {
                // Guard against a database that does not have the table, such as one that
                // was only partially created, or a sync database from before the table was added
                if (!LogData.TableExists(cmd, "LogData"))
                    return new List<Dictionary<string, object>>();

                return LogData.DumpTable(cmd, "LogData", "ID", offset, pagesize);
            }
        }
        finally
        {
            await dbLock.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads a page of the log of a backup together with the entries of the server log for that backup.
    /// When the database of the backup does not exist yet, or is in use by a running task, only the
    /// entries of the server log are returned, and the result says why.
    /// </summary>
    private static async Task<CombinedLogOutputDto> ExecuteGetCombinedLog(Connection connection, IDatabaseLockTracker databaseLockTracker, IBackup bk, long? offset, long pagesize)
    {
        var size = (int)Math.Max(10, Math.Min(500, pagesize));
        var backupId = long.Parse(bk.ID!); // A stored backup has an ID

        // The server database is shared, so each read takes the lock of the connection
        List<CombinedLogEntryDto> ReadServer(long? before, long? at, int? limit)
        {
            List<CombinedLogEntryDto> result = [];
            connection.ExecuteWithCommand(cmd => result = CombinedLog.ReadServerLog(cmd, backupId, before, at, limit));
            return result;
        }
        var server = new CombinedLog.Source((before, limit) => ReadServer(before, null, limit), at => ReadServer(null, at, null));

        CombinedLogOutputDto ServerOnly(string reason)
        {
            var (entries, next) = CombinedLog.ReadPage([server], offset, size);
            return new CombinedLogOutputDto(entries, false, reason, next);
        }

        var dbpath = Runner.GetEffectiveDBPath(bk);
        if (!File.Exists(dbpath))
            return ServerOnly("missing");

        var dbLock = databaseLockTracker.TryAcquire(dbpath);
        if (dbLock == null)
            return ServerOnly("locked");

        try
        {
            using (var con = Library.SQLiteHelper.SQLiteLoader.LoadConnection(dbpath))
            using (var cmd = con.CreateCommand())
            {
                var sources = new List<CombinedLog.Source> { server };
                // A database that was only partially created has no log yet
                if (LogData.TableExists(cmd, "LogData"))
                    sources.Add(new CombinedLog.Source(
                        (before, limit) => CombinedLog.ReadBackupLog(cmd, before, null, limit),
                        at => CombinedLog.ReadBackupLog(cmd, null, at, null)));

                var (entries, next) = CombinedLog.ReadPage(sources, offset, size);
                return new CombinedLogOutputDto(entries, true, null, next);
            }
        }
        finally
        {
            await dbLock.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<List<Dictionary<string, object>>> ExecuteGetRemotelog(Connection connection, IDatabaseLockTracker databaseLockTracker, IBackup bk, long? offset, long pagesize)
    {
        var dbpath = Runner.GetEffectiveDBPath(bk);
        if (!File.Exists(dbpath))
            return new List<Dictionary<string, object>>();

        var dbLock = databaseLockTracker.TryAcquire(dbpath)
            ?? throw new DatabaseLockedException(dbpath);

        try
        {
            using (var con = Library.SQLiteHelper.SQLiteLoader.LoadConnection(dbpath))
            using (var cmd = con.CreateCommand())
            {
                if (!LogData.TableExists(cmd, "RemoteOperation"))
                    return new List<Dictionary<string, object>>();

                var dt = LogData.DumpTable(cmd, "RemoteOperation", "ID", offset, pagesize);

                // Unwrap raw data to a string. Both the backup and the sync database are
                // served here; the sync database stores the data as text, which is left as-is
                foreach (var n in dt)
                    try { n["Data"] = System.Text.Encoding.UTF8.GetString((byte[])n["Data"]); }
                    catch { }

                return dt;
            }
        }
        finally
        {
            await dbLock.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task<IEnumerable<IListResultFileset>> ExecuteGetFilesetsAsync(IQueueRunnerService queueRunnerService, IBackup bk, bool includeMetadata, bool fromRemoteOnly)
    {
        var extra = new Dictionary<string, string?>
        {
            ["list-sets-only"] = "true"
        };
        if (includeMetadata)
            extra["list-sets-only"] = "false";
        if (fromRemoteOnly)
            extra["no-local-db"] = "true";

        // Retries will hang the http request
        extra["number-of-retries"] = "0";

        try
        {
            var r = await queueRunnerService.RunImmediatelyAsync(Runner.CreateTask(DuplicatiOperation.List, bk, extra)).ConfigureAwait(false) as IListResults;
            if (r == null)
                throw new ServerErrorException("No result from list operation");

            if (r.EncryptedFiles && bk.Settings.Any(x => string.Equals("--no-encryption", x.Name, StringComparison.OrdinalIgnoreCase)))
                throw new ServerErrorException("encrypted-storage");

            return r.Filesets;
        }
        catch (FolderMissingException)
        {
            throw new ServerErrorException("folder-missing");
        }
    }

    public static void RemovePasswords(IBackup backup)
    {
        backup.RemoveSensitiveInformation();
    }

    private static Dto.ExportCommandlineDto ExecuteGetExportCmdline(Connection connection, IBackup backup, bool exportPasswords)
    {
        if (!exportPasswords)
            RemovePasswords(backup);

        return new Dto.ExportCommandlineDto(Runner.GetCommandLine(connection, Runner.CreateTask(DuplicatiOperation.BackupOrSync, backup), exportPasswords));
    }

    private static Dto.ExportArgsOnlyDto ExecuteGetExportArgsOnly(Connection connection, IBackup backup, bool exportPasswords)
    {
        if (!exportPasswords)
            RemovePasswords(backup);

        var parts = Runner.GetCommandLineParts(connection, Runner.CreateTask(DuplicatiOperation.BackupOrSync, backup), exportPasswords);
        return new Dto.ExportArgsOnlyDto(
            parts.First(),
            parts.Skip(1).Where(x => !x.StartsWith("--", StringComparison.Ordinal)),
            parts.Skip(1).Where(x => x.StartsWith("--", StringComparison.Ordinal))
        );
    }

    /// <summary>
    /// Gets the global advanced options of the server for an exported file. They are exported apart
    /// from the backup's own settings, so the import can decide what to do with them.
    /// </summary>
    /// <param name="connection">The database connection holding the global options</param>
    /// <param name="exportPasswords">Whether options that hold a password are exported</param>
    /// <returns>The global advanced options</returns>
    private static Setting[] GetGlobalSettingsForExport(Connection connection, bool exportPasswords)
        => connection.Settings
            .Where(x => !string.IsNullOrWhiteSpace(x.Name) && x.Name.StartsWith("--", StringComparison.Ordinal))
            .Where(x => exportPasswords || !Connection.PasswordFieldNames.Contains(x.Name))
            // An address to report to is exported, but not the user name and password in it
            .Select(x => new Setting { Name = x.Name, Value = exportPasswords ? x.Value : QuerystringMasking.RemoveFromUrlOption(x.Name, x.Value, Connection.PasswordFieldNames) ?? "", Filter = x.Filter })
            .ToArray();

    private static (byte[] Data, string Filename) ExecuteGetExport(Connection connection, IBackup backup, bool exportPasswords, string? passphrase)
    {
        if (!exportPasswords)
            RemovePasswords(backup);

        byte[] data = EncodeDataForExport(connection, backup, passphrase, GetGlobalSettingsForExport(connection, exportPasswords));

        string filename = Uri.EscapeDataString(backup.Name + "-duplicati-config.json");
        if (!string.IsNullOrWhiteSpace(passphrase))
            filename += ".aes";

        return (data, filename);
    }

    private static byte[] EncodeDataForExport(Connection connection, IBackup bk, string? passphrase, Setting[] globalSettings)
    {
        var ipx = connection.PrepareBackupForExport(bk);
        ipx.GlobalSettings = globalSettings;

        using var ms = new MemoryStream();
        JsonSerializer.Serialize(ms, ipx, new JsonSerializerOptions()
        {
            WriteIndented = true,
            Converters = {
                new JsonStringEnumConverter(),
                new DayOfWeekStringEnumConverter()
            }
        });

        if (string.IsNullOrWhiteSpace(passphrase))
            return ms.ToArray();

        ms.Position = 0;

        using var ms2 = new MemoryStream();
        using (var m = new Library.Encryption.AESEncryption(passphrase, new Dictionary<string, string>()))
            m.Encrypt(ms, ms2);

        return ms2.ToArray();
    }

    private static Dto.IsDbUsedElsewhereDto ExecuteGetIsdbUsedElsewhere(IBackup bk)
        => new Dto.IsDbUsedElsewhereDto(Library.Main.CLIDatabaseLocator.IsDatabasePathInUse(bk.DBPath!)); // A stored backup has a database path

    internal static Dto.IsBackupActiveDto ExecuteGetIsActive(IQueueRunnerService queueRunnerService, IBackup bk)
    {
        if (queueRunnerService.GetActiveTaskForBackup(bk.ID) != null)
            return new Dto.IsBackupActiveDto("OK", true);

        if (queueRunnerService.GetCurrentTasks().Any(x => x?.BackupID == null || x.BackupID == bk.ID))
            return new Dto.IsBackupActiveDto("OK", true);

        return new Dto.IsBackupActiveDto("OK", false);
    }
}
