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
using Duplicati.Library.Interface;

namespace Duplicati.Library.Main
{
    /// <summary>
    /// Speed limits for times of the day, such as a lower upload limit during working hours (#2921).
    /// A schedule is a list of windows separated by <c>;</c>, each written as
    /// <c>[days] HH:mm-HH:mm=size</c>, for example <c>Mon-Fri 08:00-18:00=1MB; 22:00-06:00=10MB</c>.
    /// The days are three letter English names, as a list (<c>Mon,Wed</c>) or a range (<c>Mon-Fri</c>),
    /// and are the days a window starts on; without days a window is every day. A window that ends
    /// before it starts runs past midnight. A window only lowers the limit: the limit that applies is
    /// the lowest of the limit of the operation and the windows that hold the time.
    /// </summary>
    internal sealed class ThrottleSchedule
    {
        /// <summary>
        /// One window of a schedule
        /// </summary>
        /// <param name="Days">The days the window starts on, or null for every day</param>
        /// <param name="Start">The time of day the window starts</param>
        /// <param name="End">The time of day the window ends, before the start if it runs past midnight</param>
        /// <param name="Limit">The limit in bytes per second, or 0 for none</param>
        private sealed record Window(IReadOnlySet<DayOfWeek>? Days, TimeSpan Start, TimeSpan End, long Limit);

        /// <summary>
        /// The names of the days, as they are written in a schedule
        /// </summary>
        private static readonly string[] DayNames = ["sun", "mon", "tue", "wed", "thu", "fri", "sat"];

        /// <summary>
        /// The windows of the schedule
        /// </summary>
        private readonly Window[] m_windows;

        private ThrottleSchedule(Window[] windows)
            => m_windows = windows;

        /// <summary>
        /// Reads a schedule
        /// </summary>
        /// <param name="value">The schedule, as written in the option</param>
        /// <param name="optionName">The name of the option, for the error message</param>
        /// <returns>The schedule, or null if the value is empty</returns>
        /// <exception cref="UserInformationException">The value cannot be read</exception>
        public static ThrottleSchedule? Parse(string? value, string optionName)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            var windows = new List<Window>();
            foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    windows.Add(ParseWindow(part));
                }
                catch (Exception ex) when (ex is not UserInformationException and not OperationCanceledException)
                {
                    throw new UserInformationException(Strings.Controller.InvalidThrottleSchedule(optionName, part, ex.Message), "InvalidThrottleSchedule", ex);
                }
            }

            return windows.Count == 0 ? null : new ThrottleSchedule(windows.ToArray());
        }

        /// <summary>
        /// Reads one window, such as <c>Mon-Fri 08:00-18:00=1MB</c>
        /// </summary>
        /// <param name="text">The window</param>
        /// <returns>The window</returns>
        private static Window ParseWindow(string text)
        {
            var eq = text.LastIndexOf('=');
            if (eq < 0)
                throw new FormatException("A window is written as \"[days] HH:mm-HH:mm=size\"");

            var limit = Library.Utility.Sizeparser.ParseSize(text[(eq + 1)..].Trim(), "kb");
            if (limit < 0)
                throw new FormatException("The size cannot be negative");

            var when = text[..eq].Trim();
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

            return new Window(days, start, end, limit);
        }

        /// <summary>
        /// Reads a time of day, such as <c>08:00</c>
        /// </summary>
        /// <param name="text">The time</param>
        /// <returns>The time of day</returns>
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
        /// <param name="text">The days</param>
        /// <returns>The days</returns>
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
        /// <param name="text">The name</param>
        /// <returns>The day</returns>
        private static DayOfWeek ParseDay(string text)
        {
            var name = text.Trim().ToLowerInvariant();
            var index = Array.FindIndex(DayNames, x => name.Length >= 3 && x == name[..3]);
            if (index < 0)
                throw new FormatException($"\"{text}\" is not a day; use Mon, Tue, Wed, Thu, Fri, Sat or Sun");
            return (DayOfWeek)index;
        }

        /// <summary>
        /// Finds the limit the windows that hold a time set
        /// </summary>
        /// <param name="localTime">The local time</param>
        /// <returns>The lowest limit of the windows that hold the time, or 0 if none limits it</returns>
        public long LimitAt(DateTime localTime)
        {
            var time = localTime.TimeOfDay;
            var limit = 0L;
            foreach (var w in m_windows)
            {
                bool holds;
                if (w.Start < w.End)
                    holds = time >= w.Start && time < w.End && StartsOn(w, localTime.DayOfWeek);
                else
                    // Past midnight, the window started the day before
                    holds = (time >= w.Start && StartsOn(w, localTime.DayOfWeek))
                        || (time < w.End && StartsOn(w, localTime.AddDays(-1).DayOfWeek));

                if (holds)
                    limit = Combine(limit, w.Limit);
            }
            return limit;
        }

        /// <summary>
        /// Tells whether a window starts on a day
        /// </summary>
        private static bool StartsOn(Window w, DayOfWeek day)
            => w.Days == null || w.Days.Contains(day);

        /// <summary>
        /// Combines two limits, where 0 is no limit, into the lower one
        /// </summary>
        /// <param name="a">A limit in bytes per second, or 0 for none</param>
        /// <param name="b">A limit in bytes per second, or 0 for none</param>
        /// <returns>The lower limit, or 0 if neither limits</returns>
        public static long Combine(long a, long b)
            => a <= 0 ? Math.Max(0, b) : b <= 0 ? a : Math.Min(a, b);
    }
}
