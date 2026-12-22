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

namespace Duplicati.Server.Database
{
    /// <summary>
    /// How much a connected console may do on this machine. The levels are ordered:
    /// each level allows less than the one before it.
    /// </summary>
    public enum ConsoleControlLevel
    {
        /// <summary>
        /// The console can do everything: use the machine's API through the connection, manage backups,
        /// install updates, queue restore tests and push settings (default)
        /// </summary>
        Full = 0,

        /// <summary>
        /// API requests forwarded through the connection are rejected. The console can still manage
        /// backups, install updates, queue restore tests and push settings.
        /// </summary>
        NoProxy = 1,

        /// <summary>
        /// As <see cref="NoProxy"/>, and the console can no longer manage backups, install updates or
        /// queue restore tests. It can still push settings, including the restore test intervals.
        /// This is what the "disable-console-control" setting did before the levels were added.
        /// </summary>
        NoBackups = 2,

        /// <summary>
        /// The console can only push what is needed to report to it: the report and activity urls,
        /// the storage credentials, the license and the reporting settings. Nothing it sends
        /// changes what runs on this machine.
        /// </summary>
        ReportingOnly = 3
    }

    /// <summary>
    /// What a console may do at each <see cref="ConsoleControlLevel"/>, and how the level
    /// is read from the stored settings
    /// </summary>
    public static class ConsoleControlLevelExtensions
    {
        /// <summary>
        /// True when API requests forwarded through the console connection are handled
        /// </summary>
        /// <param name="level">The console control level</param>
        public static bool AllowsProxiedCommands(this ConsoleControlLevel level)
            => level <= ConsoleControlLevel.Full;

        /// <summary>
        /// True when the console may decide what runs on this machine: push backup configurations,
        /// install updates and queue restore tests
        /// </summary>
        /// <param name="level">The console control level</param>
        public static bool AllowsManagement(this ConsoleControlLevel level)
            => level <= ConsoleControlLevel.NoProxy;

        /// <summary>
        /// True when settings from the console that change how the local backups run, such as
        /// the restore test intervals, are stored and used
        /// </summary>
        /// <param name="level">The console control level</param>
        public static bool AllowsJobSettings(this ConsoleControlLevel level)
            => level <= ConsoleControlLevel.NoBackups;

        /// <summary>
        /// The value of the legacy "disable-console-control" setting that goes with a level.
        /// Every level but <see cref="ConsoleControlLevel.Full"/> is stored as disabled, so a version
        /// that only knows the legacy setting restricts the console more, not less.
        /// </summary>
        /// <param name="level">The console control level</param>
        public static bool ToLegacyDisabled(this ConsoleControlLevel level)
            => level != ConsoleControlLevel.Full;

        /// <summary>
        /// Parses a level by its name, ignoring case; numbers and combined values are not accepted
        /// </summary>
        /// <param name="value">The value to parse</param>
        /// <param name="level">The parsed level</param>
        /// <returns>True when the value names a level</returns>
        public static bool TryParse(string? value, out ConsoleControlLevel level)
        {
            level = ConsoleControlLevel.Full;
            if (string.IsNullOrWhiteSpace(value))
                return false;

            foreach (var candidate in Enum.GetValues<ConsoleControlLevel>())
                if (string.Equals(candidate.ToString(), value.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    level = candidate;
                    return true;
                }

            return false;
        }

        /// <summary>
        /// Gets the level from the stored level and the stored legacy "disable-console-control" setting.
        /// The legacy setting decides when the two disagree: it is the only one written by a version
        /// from before the levels, so a console that was disabled there stays disabled, and one that
        /// was enabled there is enabled.
        /// </summary>
        /// <param name="storedLevel">The stored "console-control-level" value</param>
        /// <param name="legacyDisabled">The stored "disable-console-control" value</param>
        /// <returns>The level in effect</returns>
        public static ConsoleControlLevel Resolve(string? storedLevel, bool legacyDisabled)
        {
            if (TryParse(storedLevel, out var level) && level.ToLegacyDisabled() == legacyDisabled)
                return level;

            return legacyDisabled ? ConsoleControlLevel.NoBackups : ConsoleControlLevel.Full;
        }
    }
}
