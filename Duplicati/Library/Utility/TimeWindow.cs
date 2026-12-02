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

#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Duplicati.Library.Utility;

/// <summary>
/// A window of time that comes back each day or on some days of the week, written as
/// <c>[days] HH:mm-HH:mm</c>, for example <c>Mon-Fri 08:00-18:00</c> or <c>22:00-06:00</c>.
/// The days are three letter English names, as a list (<c>Mon,Wed</c>) or a range (<c>Mon-Fri</c>),
/// and are the days the window starts on; without days the window is every day. A window that ends
/// before it starts runs past midnight.
/// </summary>
/// <param name="Days">The days the window starts on, or null for every day</param>
/// <param name="Start">The time of day the window starts</param>
/// <param name="End">The time of day the window ends, before the start if it runs past midnight</param>
public sealed record TimeWindow(IReadOnlySet<DayOfWeek>? Days, TimeSpan Start, TimeSpan End)
{
    /// <summary>
    /// The names of the days, as they are written in a window
    /// </summary>
    private static readonly string[] DayNames = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

    /// <summary>
    /// Reads a window, such as <c>Mon-Fri 08:00-18:00</c>
    /// </summary>
    /// <param name="text">The window</param>
    /// <returns>The window</returns>
    /// <exception cref="FormatException">The text is not a window</exception>
    public static TimeWindow Parse(string text)
    {
        var when = text.Trim();
        IReadOnlySet<DayOfWeek>? days = null;
        var space = when.LastIndexOf(' ');
        if (space > 0)
        {
            days = ParseDays(when[..space].Trim());
            when = when[(space + 1)..];
        }

        var times = when.Split('-');
        if (times.Length != 2)
            throw new FormatException("The times are written as \"HH:mm-HH:mm\"");

        var start = ParseTime(times[0]);
        var end = ParseTime(times[1]);
        if (start == end)
            throw new FormatException("A window cannot start and end at the same time");

        return new TimeWindow(days, start, end);
    }

    /// <summary>
    /// Reads a time of day, such as <c>08:00</c>
    /// </summary>
    private static TimeSpan ParseTime(string text)
    {
        var t = TimeSpan.ParseExact(text.Trim(), ["h\\:mm", "hh\\:mm"], CultureInfo.InvariantCulture);
        if (t < TimeSpan.Zero || t >= TimeSpan.FromDays(1))
            throw new FormatException($"\"{text}\" is not a time of day");
        return t;
    }

    /// <summary>
    /// Reads the days, such as <c>Mon-Fri</c> or <c>Sat,Sun</c>
    /// </summary>
    private static IReadOnlySet<DayOfWeek> ParseDays(string text)
    {
        var days = new HashSet<DayOfWeek>();
        foreach (var item in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var range = item.Split('-');
            if (range.Length == 1)
            {
                days.Add(ParseDay(range[0]));
            }
            else if (range.Length == 2)
            {
                // A range can wrap around the end of the week, such as Fri-Mon
                var first = (int)ParseDay(range[0]);
                var last = (int)ParseDay(range[1]);
                for (var d = first; ; d = (d + 1) % 7)
                {
                    days.Add((DayOfWeek)d);
                    if (d == last)
                        break;
                }
            }
            else
            {
                throw new FormatException($"\"{item}\" is not a day or a range of days");
            }
        }
        return days;
    }

    /// <summary>
    /// Reads the name of a day, such as <c>Mon</c>
    /// </summary>
    private static DayOfWeek ParseDay(string text)
    {
        var name = text.Trim().ToLowerInvariant();
        var index = Array.FindIndex(DayNames, x => name.Length >= 3 && x == name[..3]);
        if (index < 0)
            throw new FormatException($"\"{text}\" is not a day; use Mon, Tue, Wed, Thu, Fri, Sat or Sun");
        return (DayOfWeek)index;
    }

    /// <summary>
    /// Tells whether the window starts on a day
    /// </summary>
    private bool StartsOn(DayOfWeek day)
        => Days == null || Days.Contains(day);

    /// <summary>
    /// Tells whether a time is in the window
    /// </summary>
    /// <param name="localTime">The time, in the time zone the window is written for</param>
    /// <returns>True if the time is in the window</returns>
    public bool Holds(DateTime localTime)
    {
        var time = localTime.TimeOfDay;
        if (Start < End)
            return time >= Start && time < End && StartsOn(localTime.DayOfWeek);

        // Past midnight, the window started the day before
        return (time >= Start && StartsOn(localTime.DayOfWeek))
            || (time < End && StartsOn(localTime.AddDays(-1).DayOfWeek));
    }

    /// <summary>
    /// Finds when the window that holds a time ends
    /// </summary>
    /// <param name="localTime">A time in the window</param>
    /// <returns>The end of the window, in the same time zone as the time</returns>
    public DateTime EndAfter(DateTime localTime)
    {
        var day = localTime.Date;
        var end = day + End;
        // A window past midnight that started today ends tomorrow
        return end > localTime ? end : end.AddDays(1);
    }

    /// <summary>
    /// Finds when a time leaves all the windows that hold it, following windows that join or overlap
    /// </summary>
    /// <param name="windows">The windows</param>
    /// <param name="localTime">The time</param>
    /// <returns>The time the windows end, or null if no window holds the time</returns>
    public static DateTime? EndOfWindows(IEnumerable<TimeWindow> windows, DateTime localTime)
    {
        var list = windows.ToList();
        if (!list.Any(w => w.Holds(localTime)))
            return null;

        var end = localTime;
        // A week of joined windows is the most that can follow each other; a schedule that is always
        // on ends after that, and is checked again then
        var limit = localTime.AddDays(7);
        while (end < limit)
        {
            var holding = list.Where(w => w.Holds(end)).ToList();
            if (holding.Count == 0)
                break;
            end = holding.Max(w => w.EndAfter(end));
        }

        return end < limit ? end : limit;
    }
}
