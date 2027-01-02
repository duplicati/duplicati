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
using Duplicati.Library.RestAPI;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serializable;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Endpoints.Shared;
using Duplicati.WebserverCore.Exceptions;
using Microsoft.AspNetCore.Mvc;
using Duplicati.WebserverCore.Middlewares;
using Duplicati.WebserverCore.Services;

namespace Duplicati.WebserverCore.Endpoints.V1.Backup;

public class BackupPost : IEndpointV1
{
    private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType<BackupPost>();

    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/backup/{id}/deletedb", async ([FromServices] Connection connection, [FromRoute] string id)
            => await ExecuteDeleteDbAsync(GetBackup(connection, id)).ConfigureAwait(false))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/enable", ([FromServices] Connection connection, [FromRoute] string id)
            => ExecuteSetEnabled(connection, GetBackup(connection, id), true))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/disable", ([FromServices] Connection connection, [FromRoute] string id)
            => ExecuteSetEnabled(connection, GetBackup(connection, id), false))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/skip-next-run", ([FromServices] Connection connection, [FromServices] ISchedulerService schedulerService, [FromRoute] string id)
            => ExecuteSkipNextRun(schedulerService, GetBackup(connection, id)))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/movedb", ([FromServices] Connection connection, [FromRoute] string id, [FromBody] Dto.UpdateDbPathInputDto input)
            => UpdateDatabasePath(connection, GetBackup(connection, id), input.path, true))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/updatedb", ([FromServices] Connection connection, [FromRoute] string id, [FromBody] Dto.UpdateDbPathInputDto input)
            => UpdateDatabasePath(connection, GetBackup(connection, id), input.path, false))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/restore", ([FromServices] Connection connection, [FromServices] IBackupTaskService backupTaskService, [FromServices] RestrictedAccess access, [FromRoute] string id, [FromBody] Dto.RestoreInputDto input, CancellationToken cancellationToken)
            => ExecuteRestoreAsync(GetBackup(connection, id), backupTaskService, access.CheckRestore(input), cancellationToken))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Restore);

        group.MapPost("/backup/{id}/createreport", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id)
            => ExecuteCreateReport(GetBackup(connection, id), queueRunnerService))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/repair", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id, Dto.RepairInputDto? input)
            => ExecuteRepair(connection, GetBackup(connection, id), queueRunnerService, input))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/repairupdate", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id, Dto.RepairInputDto? input)
            => ExecuteRepairUpdate(connection, GetBackup(connection, id), queueRunnerService, input))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/vacuum", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id)
            => ExecuteVacuum(GetBackup(connection, id), queueRunnerService))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/verify", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id)
            => ExecuteVerify(GetBackup(connection, id), queueRunnerService))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/compact", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id)
            => ExecuteCompact(GetBackup(connection, id), queueRunnerService))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/start", ([FromServices] Connection connection, [FromServices] IBackupTaskService backupTaskService, [FromRoute] string id, [FromQuery] bool? skipQueue)
            => ExecuteRunBackup(GetBackup(connection, id), skipQueue ?? false, backupTaskService))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Backup);

        group.MapPost("/backup/{id}/run", ([FromServices] Connection connection, [FromServices] IBackupTaskService backupTaskService, [FromRoute] string id, [FromQuery] bool? skipQueue)
            => ExecuteRunBackup(GetBackup(connection, id), skipQueue ?? false, backupTaskService))
            .RequireAuthorization().AllowRestrictedLogin(RestrictedLoginLevel.Backup);

        group.MapPost("/backup/{id}/report-remote-size", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id)
            => ExecuteReportRemoteSize(GetBackup(connection, id), queueRunnerService))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/copytotemp", ([FromServices] Connection connection, [FromRoute] string id, [FromQuery(Name = CopyToTempDestination.QueryParameter)] string? destination)
            => ExecuteCopyToTemp(GetBackup(connection, id), connection, destination))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/make-primary", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id, [FromQuery(Name = PrimaryDestinationSwap.QueryParameter)] string? destination)
            => ExecuteMakePrimary(GetBackup(connection, id), connection, queueRunnerService, destination))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/restore-task-config", ([FromServices] Connection connection, [FromServices] IQueueRunnerService queueRunnerService, [FromRoute] string id)
            => ExecuteRestoreTaskConfigAsync(connection, queueRunnerService, GetBackup(connection, id)))
            .RequireAuthorization();

        group.MapPost("/backup/{id}/importfromtemp", ([FromServices] Connection connection, [FromServices] IBackupListService backupListService, [FromBody] ImportBackupFromTempDto input)
            => ExecuteImportFromTemp(input, connection, backupListService))
            .RequireAuthorization();
    }

    private static IBackup GetBackup(Connection connection, string id)
        => connection.GetBackup(id) ?? throw new NotFoundException("Backup not found");

    private static Task ExecuteDeleteDbAsync(IBackup backup)
    {
        // Delete the effective database (honoring a "--dbpath" advanced option) so the database the
        // backup actually uses is removed, not a stale DBPath that may not exist (see issue #1698).
        // The job log is kept next to it, and a recreate of the database takes it back (issue #2365).
        // A backup without a database path has no database to delete
        var dbpath = Runner.GetEffectiveDBPath(backup);
        return string.IsNullOrWhiteSpace(dbpath)
            ? Task.CompletedTask
            : Library.Main.Database.Local.LocalJobLog.DeleteDatabaseKeepingLogAsync(dbpath, CancellationToken.None);
    }

    private static void ExecuteSetEnabled(Connection connection, IBackup backup, bool enabled)
    {
        if (backup.IsTemporary)
            throw new BadRequestException("Cannot enable or disable a temporary backup");

        connection.SetBackupEnabled(backup, enabled);
    }

    private static Dto.SkipNextRunOutputDto ExecuteSkipNextRun(ISchedulerService schedulerService, IBackup backup)
    {
        if (backup.IsTemporary)
            throw new BadRequestException("Cannot skip a run of a temporary backup");

        var next = schedulerService.SkipNextRun(backup.ID!) // A stored backup has an ID
            ?? throw new BadRequestException("The backup has no schedule");

        return new Dto.SkipNextRunOutputDto("OK", next);
    }

    private static void UpdateDatabasePath(Connection connection, IBackup backup, string targetpath, bool move)
    {
        if (string.IsNullOrWhiteSpace(targetpath))
            throw new BadRequestException("No target path supplied");
        if (!Path.IsPathRooted(targetpath))
            throw new BadRequestException("Target path is relative, please supply a fully qualified path");

        // The stored path is not used then, so moving it does nothing for the backup, and the file can be missing
        if (Runner.GetEffectiveDBPath(backup) != backup.DBPath)
            throw new BadRequestException("The database path is set with the advanced option \"dbpath\", change it there");

        if (move && (File.Exists(targetpath) || Directory.Exists(targetpath)))
            throw new ConflictException("A file already exists at the new location");

        if (move)
        {
            // The sync databases of the additional destinations are named after the database, and a
            // backup only finds them next to it under its name, so they are moved and renamed with it
            var targetFolder = Path.GetDirectoryName(Path.GetFullPath(targetpath)) ?? "";
            var syncDatabases = Library.Main.Operation.RemoteSyncConfig.FindSyncDatabasesOfJob(backup.DBPath!) // A stored backup has a database path
                .Select(x => (Source: x.Path, Target: Path.Combine(targetFolder, Path.GetFileNameWithoutExtension(targetpath) + x.Suffix)))
                .ToList();
            if (syncDatabases.Any(x => File.Exists(x.Target) || Directory.Exists(x.Target)))
                throw new ConflictException("A file already exists at the new location");

            File.Move(backup.DBPath!, targetpath);

            foreach (var (source, target) in syncDatabases)
                try
                {
                    File.Move(source, target);
                }
                catch (Exception ex)
                {
                    // The database of the job is already moved. Without its sync database, a destination is listed again
                    Library.Logging.Log.WriteWarningMessage(LOGTAG, "SyncDatabaseMoveFailed", ex, "Failed to move the sync database {0} to {1}: {2}", source, target, ex.Message);
                }
        }

        connection.UpdateBackupDBPath(backup, targetpath);
    }



    private static async Task<Dto.TaskStartedDto> ExecuteRestoreAsync(IBackup backup, IBackupTaskService backupTaskService, Dto.RestoreInputDto input, CancellationToken cancellationToken)
        => new Dto.TaskStartedDto("OK", (await backupTaskService.StartRestoreAsync(backup, input, cancellationToken).ConfigureAwait(false)).TaskID);

    private static Dto.TaskStartedDto ExecuteCreateReport(IBackup backup, IQueueRunnerService queueRunnerService)
        => new Dto.TaskStartedDto("OK", queueRunnerService.AddTask(Runner.CreateTask(DuplicatiOperation.CreateReport, backup)));

    private static Dto.TaskStartedDto ExecuteReportRemoteSize(IBackup backup, IQueueRunnerService queueRunnerService)
        => new Dto.TaskStartedDto("OK", queueRunnerService.AddTask(Runner.CreateTask(DuplicatiOperation.ListRemote, backup)));

    private static Dto.TaskStartedDto ExecuteRepair(Connection connection, IBackup backup, IQueueRunnerService queueRunnerService, Dto.RepairInputDto? input)
        => DoRepair(connection, backup, false, queueRunnerService, input);

    private static Dto.TaskStartedDto ExecuteRepairUpdate(Connection connection, IBackup backup, IQueueRunnerService queueRunnerService, Dto.RepairInputDto? input)
        => DoRepair(connection, backup, true, queueRunnerService, input);

    private static Dto.TaskStartedDto ExecuteVacuum(IBackup backup, IQueueRunnerService queueRunnerService)
        => new Dto.TaskStartedDto("OK", queueRunnerService.AddTask(Runner.CreateTask(DuplicatiOperation.Vacuum, backup)));

    private static Dto.TaskStartedDto ExecuteVerify(IBackup backup, IQueueRunnerService queueRunnerService)
        => new Dto.TaskStartedDto("OK", queueRunnerService.AddTask(Runner.CreateTask(DuplicatiOperation.Verify, backup)));

    private static Dto.TaskStartedDto ExecuteCompact(IBackup backup, IQueueRunnerService queueRunnerService)
        => new Dto.TaskStartedDto("OK", queueRunnerService.AddTask(Runner.CreateTask(DuplicatiOperation.Compact, backup)));

    private static Dto.TaskStartedDto DoRepair(Connection connection, IBackup backup, bool repairUpdate, IQueueRunnerService queueRunnerService, Dto.RepairInputDto? input)
    {
        // These are all props on the input object
        var extra = new Dictionary<string, string?>();
        if (input != null)
        {
            if (input.only_paths.HasValue)
                extra["repair-only-paths"] = input.only_paths.Value.ToString();
            if (!string.IsNullOrWhiteSpace(input.time))
            {
                extra["time"] = input.time;
                extra["ignore-update-if-version-exists"] = "true";
            }
            if (!string.IsNullOrWhiteSpace(input.version))
            {
                extra["version"] = input.version;
                extra["ignore-update-if-version-exists"] = "true";
            }

            // If the call explicitly asks for a refresh lock info, we use that
            if (input.refresh_lock_info != null)
                extra["repair-refresh-lock-info"] = input.refresh_lock_info.Value.ToString();
        }

        if (!extra.ContainsKey("repair-refresh-lock-info"))
        {
            var refresh = DetermineLockRefresh(backup.Settings) ?? DetermineLockRefresh(connection.Settings);
            if (!string.IsNullOrWhiteSpace(refresh))
                extra["repair-refresh-lock-info"] = refresh;
        }

        var filters = input?.paths ?? [];

        return new Dto.TaskStartedDto("OK", queueRunnerService.AddTask(Runner.CreateTask(repairUpdate ? DuplicatiOperation.RepairUpdate : DuplicatiOperation.Repair, backup, extra, filters)));
    }

    private static string? DetermineLockRefresh(IEnumerable<ISetting> settings)
    {
        var refresh = settings.FirstOrDefault(x => string.Equals(x.Name.TrimStart('-'), "repair-refresh-lock-info"));
        if (refresh != null)
            return refresh.Value ?? "true";

        var lock_duration = settings.FirstOrDefault(x => string.Equals(x.Name.TrimStart('-'), "remote-file-lock-duration"));
        if (lock_duration != null)
        {
            try
            {
                var ts = Library.Utility.Timeparser.ParseTimeSpan(lock_duration.Value);
                if (ts.Ticks > 0)
                    return "true";
            }
            catch
            {
                // We don't know what the lock duration is, but assume it is non-zero
                return "true";
            }
        }

        return null;
    }

    private static Dto.TaskStartedDto ExecuteRunBackup(IBackup backup, bool skipQueue, IBackupTaskService backupTaskService)
        => new Dto.TaskStartedDto("OK", backupTaskService.StartBackup(backup, skipQueue).TaskID);

    private static Dto.CreateBackupDto ExecuteCopyToTemp(IBackup backup, Connection connection, string? destination)
    {
        // The destination is checked before the copy is made
        var target = CopyToTempDestination.Resolve(backup, destination);
        // The backup serialized here is never null, so neither is the copy read back
        var ipx = Serializer.Deserialize<Server.Database.Backup>(new StringReader(JsonSerializer.Serialize(backup, Serializer.JsonOptions)))!;
        if (target != null)
            CopyToTempDestination.Apply(ipx, target);

        using (var tf = new Library.Utility.TempFile())
            ipx.SetDBPath(tf);
        ipx.ID = null;

        var assignedId = connection.RegisterTemporaryBackup(ipx, null);
        return new Dto.CreateBackupDto(assignedId, true);
    }

    internal static void ExecuteMakePrimary(IBackup backup, Connection connection, IQueueRunnerService queueRunnerService, string? destination)
    {
        if (backup.IsTemporary)
            throw new BadRequestException("Cannot change the destinations of a temporary backup");

        // A running task has already read the destinations, and would leave them in the state the swap expects them not to be in
        if (queueRunnerService.GetActiveTaskForBackup(backup.ID) != null)
            throw new ConflictException("The destinations cannot be changed while the backup is running");

        PrimaryDestinationSwap.Apply(backup, destination);

        var scheduleId = connection.GetScheduleIDsFromTags(["ID=" + backup.ID]).FirstOrDefault(-1);
        connection.AddOrUpdateBackupAndSchedule(backup, scheduleId < 0 ? null : connection.GetSchedule(scheduleId));
    }

    private static async Task<IEnumerable<RestoreTaskConfigElementDto>> ExecuteRestoreTaskConfigAsync(Connection connection, IQueueRunnerService queueRunnerService, IBackup backup)
    {
        using var tempFolder = new Library.Utility.TempFolder();
        var r = await queueRunnerService.RunImmediatelyAsync(Runner.CreateRestoreControlFilesTask(backup, tempFolder, [Runner.TaskSetupFilename])).ConfigureAwait(false) as Library.Interface.IRestoreControlFilesResults;

        var restoredFile = r?.Files?.Where(x => x.EndsWith(Runner.TaskSetupFilename))?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(restoredFile) || !File.Exists(restoredFile))
            return [];

        using var sr = new StreamReader(restoredFile);
        var taskData = Serializer.Deserialize<Server.Serializable.ImportExportStructure[]>(sr);

        var result = new List<RestoreTaskConfigElementDto>();
        foreach (var item in taskData ?? [])
        {
            if (item.Backup == null)
                continue;

            item.Backup.ID = null;
            item.Backup.SetDBPath(null);
            item.Backup.RunAfterBackupID = null;

            var assignedId = connection.RegisterTemporaryBackup(item.Backup, item.Schedule);

            // Create a version without sensitive information for display purposes
            var tempBk = item.Backup.Clone();
            tempBk.RemoveSensitiveInformation();

            result.Add(new RestoreTaskConfigElementDto()
            {
                BackupId = assignedId,
                Name = tempBk.Name,
                OperationType = tempBk.OperationType,
                DisplayNames = item.DisplayNames,
                AdditionalTargetUrls = (tempBk.AdditionalTargetURLs ?? []).Select(x => x.TargetUrl).ToList(),
                TargetURLDisplay = tempBk.TargetURL,
                Metadata = tempBk.Metadata
            });
        }
        return result;
    }

    private static ImportBackupOutputDto ExecuteImportFromTemp(ImportBackupFromTempDto input, Connection connection, IBackupListService backupListService)
    {
        var source = connection.GetTemporaryBackup(input.BackupId);
        if (source == null)
            throw new BadRequestException("No such temporary backup");

        var ipx = new ImportExportStructure()
        {
            CreatedByVersion = Library.AutoUpdater.UpdaterManager.SelfVersion.Version ?? "Unknown",
            Backup = (Server.Database.Backup)source.Value.Backup,
            Schedule = (Server.Database.Schedule?)source.Value.Schedule,
            DisplayNames = new Dictionary<string, string>()
        };

        using var tempfile = new Library.Utility.TempFile();
        var passphrase = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        File.WriteAllBytes(tempfile, BackupImportExportHandler.ExportToJSON(ipx, passphrase));

        var res = backupListService.Import(false, input.ImportMetadata, input.Direct, false, passphrase, tempfile, null);
        connection.UnregisterTemporaryBackup(source.Value.Backup);

        return res;
    }
}
