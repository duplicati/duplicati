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
using Duplicati.Library.RestAPI;
using Duplicati.Library.Utility;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Exceptions;
using Microsoft.AspNetCore.Mvc;

namespace Duplicati.WebserverCore.Endpoints.V1.Backup;

public class BackupPutDelete : IEndpointV1
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapPut("/backup/{id}", ([FromServices] Connection connection, [FromRoute] string id, [FromBody] Dto.BackupAndScheduleInputDto input)
            => ExecutePut(GetBackup(connection, id), connection, input))
            .RequireAuthorization();

        group.MapDelete("/backup/{id}", ([FromServices] Connection connection, [FromServices] ISchedulerService schedulerService, [FromServices] IQueueRunnerService queueRunnerService, [FromServices] LiveControls liveControls, [FromServices] IHttpContextAccessor httpContextAccessor, [FromRoute] string id, [FromQuery(Name = "delete-remote-files")] bool? delete_remote_files, [FromQuery(Name = "delete-local-db")] bool? delete_local_db, [FromQuery] bool? force, [FromQuery(Name = RemoteDestinationDelete.QueryParameter)] string[]? remote_destinations) =>
        {
            var backup = GetBackup(connection, id);
            // The destinations are checked before a running task of the job is stopped
            // The binding gives an empty list when the parameter is left out, which is not the same as naming no destination
            var named = httpContextAccessor.HttpContext?.Request.Query.ContainsKey(RemoteDestinationDelete.QueryParameter) == true;
            var destinations = RemoteDestinationDelete.Resolve(backup, named ? remote_destinations ?? [] : null, delete_remote_files);
            var res = ExecuteDelete(backup, schedulerService, queueRunnerService, liveControls, delete_remote_files ?? false, delete_local_db, force ?? false, destinations);
            if (res.Status != "OK" && httpContextAccessor.HttpContext != null)
                httpContextAccessor.HttpContext.Response.StatusCode = 500;
            return res;
        })
        .RequireAuthorization();
    }

    private static IBackup GetBackup(Connection connection, string id)
        => connection.GetBackup(id) ?? throw new NotFoundException("Backup not found");

    private static void ExecutePut(IBackup existing, Connection connection, Dto.BackupAndScheduleInputDto input)
    {
        // TODO: This method and "POST /backups" are 99% identical

        if (input.Backup == null)
            throw new BadRequestException("No backup data found in request body");


        try
        {
            var backup = new Server.Database.Backup()
            {
                ID = existing.ID,
                Name = input.Backup.Name ?? existing.Name,
                Description = input.Backup.Description ?? existing.Description,
                Tags = input.Backup.Tags ?? existing.Tags,
                TargetURL = input.Backup.TargetURL ?? existing.TargetURL,
                ConnectionStringID = input.Backup.HasConnectionStringID
                    ? (input.Backup.ConnectionStringID ?? -1)
                    : existing.ConnectionStringID,
                OperationType = input.Backup.OperationType ?? existing.OperationType,
                Enabled = input.Backup.Enabled ?? existing.Enabled,
                RunAfterBackupID = input.Backup.HasRunAfterBackupID
                    ? (string.IsNullOrWhiteSpace(input.Backup.RunAfterBackupID) ? null : input.Backup.RunAfterBackupID)
                    : existing.RunAfterBackupID,
                RunAfterCondition = input.Backup.RunAfterCondition ?? existing.RunAfterCondition,
                Sources = input.Backup.Sources ?? existing.Sources,
                Settings = input.Backup.Settings?.Select(x => (Server.Serialization.Interface.ISetting)new Setting()
                {
                    Name = x.Name,
                    Value = x.Value,
                    Filter = x.Filter
                }).ToArray() ?? existing.Settings,
                Filters = input.Backup.Filters?.Select(x => (Server.Serialization.Interface.IFilter)new Filter()
                {
                    Order = x.Order,
                    Include = x.Include,
                    Expression = x.Expression
                }).ToArray() ?? existing.Filters,
                Metadata = input.Backup.Metadata,
                AdditionalTargetURLs = input.Backup.AdditionalTargetURLs?.Select(x => new TargetUrlEntry
                {
                    TargetUrlKey = x.UrlKey ?? Guid.NewGuid().ToString("D"),
                    TargetUrl = x.TargetUrl,
                    Mode = x.Mode ?? "inline",
                    Interval = x.Interval,
                    ConnectionStringID = x.ConnectionStringID,
                    Options = x.Options
                }).ToList<ITargetUrlEntry>() ?? existing.AdditionalTargetURLs?.ToList() ?? new List<ITargetUrlEntry>()
            };

            var connectionStrings = connection.GetConnectionStrings().ToDictionary(x => x.ID, x => x.BaseUrl);
            // A schedule, or a schedule field, that the client left out keeps its current value
            var existingScheduleId = connection.GetScheduleIDsFromTags(["ID=" + existing.ID]).FirstOrDefault(-1);
            var existingSchedule = existingScheduleId < 0 ? null : connection.GetSchedule(existingScheduleId);
            ISchedule? schedule;
            if (!input.HasSchedule)
                schedule = existingSchedule;
            else if (input.Schedule == null)
                schedule = null;
            else
            {
                var updated = new Schedule()
                {
                    ID = input.Schedule.ID,
                    Tags = input.Schedule.Tags,
                    Time = input.Schedule.Time ?? existingSchedule?.Time ?? new DateTime(0),
                    Repeat = input.Schedule.Repeat ?? existingSchedule?.Repeat,
                    LastRun = input.Schedule.LastRun ?? new DateTime(0),
                    Rule = input.Schedule.Rule
                };
                // The days are stored in Rule, and setting AllowedDays to null removes them from it
                var allowedDays = input.Schedule.AllowedDays ?? existingSchedule?.AllowedDays;
                if (allowedDays != null)
                    updated.AllowedDays = allowedDays;
                schedule = updated;
            }

            if (backup.IsTemporary && !existing.IsTemporary)
                throw new BadRequestException("Cannot update a temporary backup with a non-temporary backup");

            lock (connection.m_lock)
            {
                if (connection.Backups.Any(x => x.Name.Equals(backup.Name, StringComparison.OrdinalIgnoreCase) && x.ID != backup.ID))
                    throw new ConflictException($"There already exists a backup with the name: {backup.Name}");

                // What was entered is only known before the stored values are put in place of the placeholders
                var entered = SecretDestinations.EnteredSecrets(backup.Settings);
                backup.UnmaskSensitiveInformation(existing, connectionStrings);
                SecretDestinations.RequireSameForUpdatedBackup(connection.Settings, existing.Settings, backup.Settings, entered);
                var err = connection.ValidateBackup(backup, schedule);
                if (!string.IsNullOrWhiteSpace(err))
                    throw new BadRequestException(err);

                connection.AddOrUpdateBackupAndSchedule(backup, schedule);
            }
        }
        catch (Exception ex)
        {
            if (ex is UserReportedHttpException)
                throw;

            throw new ServerErrorException($"Unable to save backup or schedule: {ex.Message}");
        }
    }

    internal static Dto.DeleteBackupOutputDto ExecuteDelete(IBackup backup, ISchedulerService schedulerService, IQueueRunnerService queueRunnerService, LiveControls liveControls, bool delete_remote_files, bool? delete_local_db, bool force, IReadOnlyList<string>? remote_destinations)
    {
        try
        {
            var nt = queueRunnerService.GetActiveTaskForBackup(backup.ID);
            if (nt != null)
            {
                if (!force)
                    return new Dto.DeleteBackupOutputDto("failed", "backup-in-progress", nt.TaskID);


                bool hasPaused = liveControls.State != LiveControls.LiveControlState.Paused;
                if (hasPaused)
                    liveControls.Pause(true);
                nt.AbortAsync().Await();

                for (int i = 0; i < 10; i++)
                {
                    if (queueRunnerService.GetActiveTaskForBackup(backup.ID) != null)
                        Thread.Sleep(1000);
                    else
                        break;
                }

                var t = queueRunnerService.GetActiveTaskForBackup(backup.ID);
                if (t != null)
                {
                    if (hasPaused)
                        liveControls.Resume();

                    return new Dto.DeleteBackupOutputDto("failed", "backup-unstoppable", t.TaskID);
                }

                if (hasPaused)
                    liveControls.Resume();
            }
        }
        catch (Exception ex)
        {
            return new Dto.DeleteBackupOutputDto("error", ex.Message, null);
        }

        var extra = new Dictionary<string, string?>();
        if (delete_local_db.HasValue)
            extra["delete-local-db"] = delete_local_db.Value.ToString();
        if (remote_destinations != null)
            extra[RemoteDestinationDelete.TaskOption] = string.Join(",", remote_destinations);
        else if (delete_remote_files)
            extra["delete-remote-files"] = "true";

        return new Dto.DeleteBackupOutputDto("OK", null, queueRunnerService.AddTask(Runner.CreateDeleteTask(backup, extra, (_) => schedulerService.Reschedule())));
    }

}
