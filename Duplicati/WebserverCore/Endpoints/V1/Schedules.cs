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
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Exceptions;
using Microsoft.AspNetCore.Mvc;

namespace Duplicati.WebserverCore.Endpoints.V1;

/// <summary>
/// Schedules that run every backup with one of their tags, so several backups can share one schedule.
/// The schedule of a single backup is kept with the backup, and these endpoints do not change it.
/// </summary>
public class Schedules : IEndpointV1
{
    /// <summary>
    /// The tag prefix of a schedule that belongs to one backup
    /// </summary>
    private const string BackupTagPrefix = "ID=";

    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/schedules", ([FromServices] Connection connection)
            => connection.Schedules.Where(IsGroupSchedule).Select(x => ToDto(connection, x)).ToArray())
            .RequireAuthorization();

        group.MapGet("/schedule/{id}", ([FromRoute] long id, [FromServices] Connection connection)
            => ToDto(connection, GetGroupSchedule(connection, id)))
            .RequireAuthorization();

        group.MapPost("/schedules", ([FromBody] Dto.GroupScheduleInputDto input, [FromServices] Connection connection) =>
        {
            if (input.Time == null)
                throw new BadRequestException("A new schedule needs a time");

            var schedule = new Schedule()
            {
                ID = -1,
                Tags = ValidateTags(input.Tags),
                Time = input.Time.Value,
                Repeat = ValidateRepeat(input.Repeat),
                LastRun = new DateTime(0),
                Rule = ""
            };
            if (input.AllowedDays != null)
                schedule.AllowedDays = input.AllowedDays;

            connection.AddOrUpdateSchedule(schedule);
            return ToDto(connection, schedule);
        })
        .RequireAuthorization();

        group.MapPut("/schedule/{id}", ([FromRoute] long id, [FromBody] Dto.GroupScheduleInputDto input, [FromServices] Connection connection) =>
        {
            var existing = GetGroupSchedule(connection, id);

            // A field that is left out keeps its current value
            var schedule = new Schedule()
            {
                ID = existing.ID,
                Tags = input.Tags == null ? existing.Tags : ValidateTags(input.Tags),
                Time = input.Time ?? existing.Time,
                Repeat = input.Repeat == null ? existing.Repeat : ValidateRepeat(input.Repeat),
                LastRun = existing.LastRun,
                Rule = existing.Rule
            };
            if (input.AllowedDays != null)
                schedule.AllowedDays = input.AllowedDays;

            connection.AddOrUpdateSchedule(schedule);
            return ToDto(connection, schedule);
        })
        .RequireAuthorization();

        group.MapDelete("/schedule/{id}", ([FromRoute] long id, [FromServices] Connection connection) =>
        {
            connection.DeleteSchedule(GetGroupSchedule(connection, id));
            return Results.Ok();
        })
        .RequireAuthorization();
    }

    /// <summary>
    /// Checks if a schedule runs backups by their tags, rather than belonging to one backup
    /// </summary>
    private static bool IsGroupSchedule(ISchedule schedule)
        => schedule.Tags is { Length: > 0 } tags && !tags.Any(x => x.StartsWith(BackupTagPrefix, StringComparison.Ordinal));

    private static ISchedule GetGroupSchedule(Connection connection, long id)
    {
        var schedule = connection.GetSchedule(id) ?? throw new NotFoundException("Schedule not found");
        if (!IsGroupSchedule(schedule))
            throw new BadRequestException("The schedule belongs to a backup, and is changed with the backup");
        return schedule;
    }

    private static string[] ValidateTags(string[]? tags)
    {
        var result = (tags ?? []).Select(x => x?.Trim() ?? "").ToArray();
        if (result.Length == 0)
            throw new BadRequestException("A schedule needs at least one tag");
        // The tags are stored as one comma-separated text
        if (result.Any(x => x.Length == 0 || x.Contains(',')))
            throw new BadRequestException("A tag cannot be empty or contain a comma");
        if (result.Any(x => x.StartsWith(BackupTagPrefix, StringComparison.Ordinal)))
            throw new BadRequestException($"A tag cannot start with {BackupTagPrefix}, which names the schedule of one backup");
        return result.Distinct().ToArray();
    }

    private static string ValidateRepeat(string? repeat)
    {
        if (string.IsNullOrWhiteSpace(repeat))
            throw new BadRequestException("A schedule needs a repetition, such as 1D");
        try
        {
            if (Library.Utility.Timeparser.ParseTimeSpan(repeat) <= TimeSpan.Zero)
                throw new BadRequestException($"The repetition is not a positive time: {repeat}");
        }
        catch (Exception ex) when (ex is not BadRequestException)
        {
            throw new BadRequestException($"The repetition is not a valid time: {repeat}");
        }
        return repeat.Trim();
    }

    private static Dto.GroupScheduleDto ToDto(Connection connection, ISchedule schedule)
        => new()
        {
            ID = schedule.ID,
            Tags = schedule.Tags ?? [],
            Time = schedule.Time,
            Repeat = schedule.Repeat,
            LastRun = schedule.LastRun,
            AllowedDays = schedule.AllowedDays,
            BackupIDs = connection.GetBackupIDsForTags(schedule.Tags ?? []).Select(x => x.ToString()).ToArray()
        };
}
