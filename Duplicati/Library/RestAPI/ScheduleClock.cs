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


using System;
using System.Globalization;
using System.Linq;
using Duplicati.Library.Utility;
using Duplicati.Server.Serialization.Interface;

namespace Duplicati.Server;

/// <summary>
/// The day of the month and the time of day that a schedule is set to
/// </summary>
/// <param name="Day">The day of the month</param>
/// <param name="TimeOfDay">The time of day</param>
internal readonly record struct ScheduleSlot(int Day, TimeSpan TimeOfDay);

/// <summary>
/// Calculates the times of a schedule on the clock of its time zone.
/// A run is moved when its time does not exist: later on the day if daylight saving time skips the hour,
/// and to the last day of a month that is too short. Only the next time is stored for a schedule, so the
/// day and time before the move are kept in the rule of the schedule until the moved run is done.
/// </summary>
internal static class ScheduleClock
{
    /// <summary>
    /// The part of the rule with the slot of a schedule whose next run was moved,
    /// as the day, the time of day, and the Unix time of the run it is for: 31T02:30:00@1928818800
    /// </summary>
    private const string SlotRule = "MovedFrom=";

    /// <summary>
    /// Checks if a repetition only has days, weeks, months or years, so it keeps the time of day
    /// </summary>
    /// <param name="repetition">The repetition interval</param>
    /// <returns><c>true</c> if the time of day is kept</returns>
    public static bool KeepsTimeOfDay(string repetition)
        => repetition.IndexOfAny(['s', 'm', 'h']) < 0 && !long.TryParse(repetition, NumberStyles.Integer, null, out _);

    /// <summary>
    /// Checks if a repetition only has months or years, so it keeps the day of the month
    /// </summary>
    /// <param name="repetition">The repetition interval</param>
    /// <returns><c>true</c> if the day of the month is kept</returns>
    private static bool KeepsDay(string repetition)
        => KeepsTimeOfDay(repetition) && repetition.IndexOfAny(['D', 'W']) < 0;

    /// <summary>
    /// Adds an interval to a time on the clock
    /// </summary>
    /// <param name="clockTime">The time on the clock</param>
    /// <param name="day">The day of the month of the schedule, which is updated if the interval does not keep it</param>
    /// <param name="repetition">The interval, which must keep the time of day</param>
    /// <returns>The time on the clock, which may be in an hour that is skipped</returns>
    public static DateTime Add(DateTime clockTime, ref int day, string repetition)
    {
        var next = DateTime.SpecifyKind(
            Timeparser.DSTAwareParseTimeInterval(repetition, DateTime.SpecifyKind(clockTime, DateTimeKind.Utc), TimeZoneInfo.Utc),
            DateTimeKind.Unspecified);

        if (KeepsDay(repetition))
            return next.AddDays(Math.Min(day, DateTime.DaysInMonth(next.Year, next.Month)) - next.Day);

        day = next.Day;
        return next;
    }

    /// <summary>
    /// Converts a time on the clock to UTC. A time that is skipped is moved later by the skipped
    /// time, and the first one is used for a time that occurs twice.
    /// </summary>
    /// <param name="clockTime">The time on the clock</param>
    /// <param name="timeZoneInfo">The time zone of the clock</param>
    /// <returns>The time in UTC</returns>
    public static DateTime ToUtc(DateTime clockTime, TimeZoneInfo timeZoneInfo)
    {
        TimeSpan offset;
        if (timeZoneInfo.IsInvalidTime(clockTime))
            offset = timeZoneInfo.GetUtcOffset(clockTime.AddDays(-1));
        else if (timeZoneInfo.IsAmbiguousTime(clockTime))
            offset = timeZoneInfo.GetAmbiguousTimeOffsets(clockTime).Max();
        else
            offset = timeZoneInfo.GetUtcOffset(clockTime);

        return DateTime.SpecifyKind(clockTime - offset, DateTimeKind.Utc);
    }

    /// <summary>
    /// Returns the time on the clock that a run was planned for
    /// </summary>
    /// <param name="time">The time of the run in UTC</param>
    /// <param name="slot">The slot of the schedule, if it is known</param>
    /// <param name="timeZoneInfo">The time zone of the clock</param>
    /// <returns>The time on the clock, which is the time before the move if daylight saving time moved the run, and
    /// the day of the month, which is the one of the slot if the month of the run does not have it</returns>
    public static (DateTime ClockTime, int Day) ToClock(DateTime time, ScheduleSlot? slot, TimeZoneInfo timeZoneInfo)
    {
        var clockTime = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(time, timeZoneInfo), DateTimeKind.Unspecified);
        if (slot is not { } s)
            return (clockTime, clockTime.Day);

        // The skipped hour can end at midnight, so the moved run is on the day after the planned one
        foreach (var date in new[] { clockTime.Date, clockTime.Date.AddDays(-1) })
        {
            var planned = date + s.TimeOfDay;
            if (timeZoneInfo.IsInvalidTime(planned) && ToUtc(planned, timeZoneInfo) == time)
            {
                clockTime = planned;
                break;
            }
        }

        var isLastDay = clockTime.Day == DateTime.DaysInMonth(clockTime.Year, clockTime.Month);
        return (clockTime, isLastDay ? Math.Max(s.Day, clockTime.Day) : clockTime.Day);
    }

    /// <summary>
    /// Returns the slot a schedule is set to
    /// </summary>
    /// <param name="schedule">The schedule</param>
    /// <param name="timeZoneInfo">The time zone of the schedule</param>
    /// <returns>The slot</returns>
    public static ScheduleSlot GetSlot(ISchedule schedule, TimeZoneInfo timeZoneInfo)
    {
        var time = new DateTime(schedule.Time.Ticks, DateTimeKind.Utc);
        var (clockTime, day) = ToClock(time, ReadSlot(schedule.Rule, time), timeZoneInfo);
        return new ScheduleSlot(day, clockTime.TimeOfDay);
    }

    /// <summary>
    /// Sets the time of the next run, and keeps the slot of the schedule if that run was moved
    /// </summary>
    /// <param name="schedule">The schedule to change</param>
    /// <param name="nextTime">The time of the next run in UTC</param>
    /// <param name="timeZoneInfo">The time zone of the schedule</param>
    public static void SetNextTime(ISchedule schedule, DateTime nextTime, TimeZoneInfo timeZoneInfo)
    {
        var next = new DateTime(nextTime.Ticks, DateTimeKind.Utc);
        var repeat = schedule.Repeat ?? string.Empty;
        var actual = ToClock(next, null, timeZoneInfo);
        var planned = ToClock(next, GetSlot(schedule, timeZoneInfo), timeZoneInfo);
        if (!KeepsTimeOfDay(repeat))
            planned = actual;
        else if (!KeepsDay(repeat))
            planned.Day = actual.Day;

        var parts = SplitRule(schedule.Rule).Where(x => !IsSlotRule(x));
        if (planned != actual)
            parts = parts.Append(FormattableString.Invariant($"{SlotRule}{planned.Day}T{planned.ClockTime.TimeOfDay:c}@{Utility.NormalizeDateTimeToEpochSeconds(next)}"));

        schedule.Rule = string.Join(";", parts);
        schedule.Time = nextTime;
    }

    /// <summary>
    /// Reads the slot from the rule of a schedule
    /// </summary>
    /// <param name="rule">The rule</param>
    /// <param name="time">The time of the next run in UTC</param>
    /// <returns>The slot, or <c>null</c> if there is none for that run, as when the time was edited since</returns>
    private static ScheduleSlot? ReadSlot(string? rule, DateTime time)
    {
        var parts = SplitRule(rule).FirstOrDefault(IsSlotRule)?[SlotRule.Length..].Split('T', '@');
        if (parts is not { Length: 3 }
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var day)
            || !TimeSpan.TryParseExact(parts[1], "c", CultureInfo.InvariantCulture, out var timeOfDay)
            || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var epoch)
            || epoch != Utility.NormalizeDateTimeToEpochSeconds(time)
            || day > 31 || timeOfDay < TimeSpan.Zero || timeOfDay >= TimeSpan.FromDays(1))
            return null;

        return new ScheduleSlot(day, timeOfDay);
    }

    private static string[] SplitRule(string? rule)
        => (rule ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries);

    private static bool IsSlotRule(string part)
        => part.StartsWith(SlotRule, StringComparison.OrdinalIgnoreCase);
}
