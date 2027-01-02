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


using Duplicati.Server.Serialization.Interface;

using System;
using System.Collections.Generic;
using System.Text;
using System.Linq;
using System.Threading;
using Duplicati.Library.Utility;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.Server.Database;

// TODO: Rewrite this class.
// It should just signal what new backups to run, and not mix with the worker thread.

namespace Duplicati.Server
{
    /// <summary>
    /// This class handles scheduled runs of backups
    /// </summary>
    public class Scheduler
    {
        private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType<Scheduler>();

        /// <summary>
        /// The server-only option that disables scheduled runs of a backup while on battery power
        /// </summary>
        public const string DISABLE_ON_BATTERY_OPTION = "disable-on-battery";

        /// <summary>
        /// The server-only option that sets the minimum time between the last completed run and a scheduled run
        /// </summary>
        public const string MIN_TIME_BETWEEN_SCHEDULED_RUNS_OPTION = "min-time-between-scheduled-runs";

        /// <summary>
        /// The server-only option that shows a notification this long before a scheduled run starts
        /// </summary>
        public const string NOTIFY_BEFORE_SCHEDULED_RUN_OPTION = "notify-before-scheduled-run";

        /// <summary>
        /// The message ID of the notification that a scheduled run starts soon
        /// </summary>
        public const string UPCOMING_SCHEDULED_RUN_MESSAGE_ID = "UpcomingScheduledRun";

        /// <summary>
        /// The server-only option that runs a backup skipped on battery power once the system is no longer on battery power
        /// </summary>
        public const string RUN_SKIPPED_ON_AC_POWER_OPTION = "run-skipped-on-ac-power";

        /// <summary>
        /// The server-only option that skips a scheduled run that was missed, for example because the machine was off, instead of running it late
        /// </summary>
        public const string SKIP_MISSED_SCHEDULED_BACKUPS_OPTION = "skip-missed-scheduled-backups";

        /// <summary>
        /// The server-only option that runs a backup when the local folder it writes to becomes available,
        /// such as when the drive that holds it is connected
        /// </summary>
        public const string RUN_WHEN_DESTINATION_CONNECTED_OPTION = "run-when-destination-connected";

        /// <summary>
        /// The server-only option that postpones a scheduled run while the local folder the backup writes to
        /// is not available, instead of letting the run fail, and runs it once the folder is available
        /// </summary>
        public const string POSTPONE_UNTIL_DESTINATION_CONNECTED_OPTION = "postpone-until-destination-connected";

        /// <summary>
        /// The server-only option that postpones a scheduled run while the connection is metered,
        /// and runs it once the connection is no longer metered
        /// </summary>
        public const string POSTPONE_ON_METERED_CONNECTION_OPTION = "postpone-on-metered-connection";

        /// <summary>
        /// The server-only option that postpones a scheduled run while the computer has no network connection,
        /// and runs it once the computer is connected again
        /// </summary>
        public const string POSTPONE_WHILE_OFFLINE_OPTION = "postpone-while-offline";

        /// <summary>
        /// How often the destinations of the backups that run when they are connected are checked
        /// </summary>
        internal static TimeSpan DestinationCheckInterval = TimeSpan.FromSeconds(30);

        /// <summary>
        /// Removes the options that are handled by the scheduler and the <see cref="NoRecentBackupMonitor"/>, as the engine and the command line do not know them
        /// </summary>
        /// <param name="options">The options to remove the scheduler options from</param>
        public static void RemoveSchedulerOptions(Dictionary<string, string?> options)
        {
            options.Remove(DISABLE_ON_BATTERY_OPTION);
            options.Remove(MIN_TIME_BETWEEN_SCHEDULED_RUNS_OPTION);
            options.Remove(NOTIFY_BEFORE_SCHEDULED_RUN_OPTION);
            options.Remove(RUN_SKIPPED_ON_AC_POWER_OPTION);
            options.Remove(SKIP_MISSED_SCHEDULED_BACKUPS_OPTION);
            options.Remove(RUN_WHEN_DESTINATION_CONNECTED_OPTION);
            options.Remove(POSTPONE_UNTIL_DESTINATION_CONNECTED_OPTION);
            options.Remove(POSTPONE_ON_METERED_CONNECTION_OPTION);
            options.Remove(POSTPONE_WHILE_OFFLINE_OPTION);
            options.Remove(NoRecentBackupMonitor.NOTIFY_WHEN_NO_BACKUP_OPTION);
        }

        /// <summary>
        /// How late a scheduled run can be noticed before it counts as missed.
        /// The scheduler sleeps until the next run and never longer than 5 minutes,
        /// so a run noticed later than this was due while the scheduler was not running
        /// </summary>
        public static readonly TimeSpan MissedRunTolerance = TimeSpan.FromMinutes(10);

        /// <summary>
        /// The thread that runs the scheduler
        /// </summary>
        private Thread m_thread;

        /// <summary>
        /// A termination flag
        /// </summary>
        private volatile bool m_terminate;

        /// <summary>
        /// The wait event
        /// </summary>
        private AutoResetEvent m_event;

        /// <summary>
        /// The data synchronization lock
        /// </summary>
        private readonly object m_lock = new object();

        /// <summary>
        /// A skipped run whose new time a pass that read the schedules before the save does not know yet
        /// </summary>
        /// <param name="Schedule">The schedule with the new time</param>
        /// <param name="Next">The new next run</param>
        /// <param name="SavedBeforeRead">Passes with a read number above this read the saved schedule; null until the save is done</param>
        private sealed record SkippedRun(ISchedule Schedule, DateTime Next, long? SavedBeforeRead);

        /// <summary>
        /// The skipped runs that a pass may not know yet, by schedule ID. Guarded by <see cref="m_lock"/>
        /// </summary>
        private readonly Dictionary<long, SkippedRun> m_skippedRuns = new();

        /// <summary>
        /// The number of the last time a pass read the schedules. Guarded by <see cref="m_lock"/>
        /// </summary>
        private long m_scheduleReads;

        /// <summary>
        /// Called by a pass after it reads the schedules, so tests can hold the pass there
        /// </summary>
        internal Action? AfterSchedulesRead { get; set; }

        /// <summary>
        /// Called by a pass after it sets the proposed schedule
        /// </summary>
        internal Action? AfterScheduleSet { get; set; }

        /// <summary>
        /// Raised when a pass sets next runs that differ from the ones before. The pass runs after
        /// the change that caused it has been announced, so the clients learn the new runs from this.
        /// </summary>
        public event EventHandler? ProposedScheduleChanged;

        /// <summary>
        /// Called when a skipped run has its new time in memory, before it is saved
        /// </summary>
        internal Action? BeforeSkipSaved { get; set; }

        /// <summary>
        /// The queue runner service
        /// </summary>
        private readonly IQueueRunnerService m_queueRunnerService;
        /// <summary>
        /// The data connection
        /// </summary>
        private readonly Connection m_dataConnection;

        /// <summary>
        /// The currently scheduled items
        /// </summary>
        private KeyValuePair<DateTime, ISchedule>[] m_schedule;

        /// <summary>
        /// List of update tasks, used to set the timestamp on the schedule once completed
        /// </summary>
        private Dictionary<Runner.IRunnerData, Tuple<ISchedule, DateTime, DateTime>> m_updateTasks;

        /// <summary>
        /// The runs that one pass of a schedule queued for several backups. The schedule is set
        /// when the last of them has finished, as they can finish in any order when tasks run together.
        /// </summary>
        /// <param name="LastJob">The run that holds the times to set on the schedule</param>
        private sealed record ScheduleGroup(Runner.IRunnerData LastJob)
        {
            /// <summary>
            /// The number of runs that have not finished
            /// </summary>
            public int Remaining { get; set; }

            /// <summary>
            /// Whether any run of the group has started
            /// </summary>
            public bool HasStarted { get; set; }
        }

        /// <summary>
        /// The group of each queued run that belongs to a group, guarded by <see cref="m_lock"/>
        /// </summary>
        private readonly Dictionary<Runner.IRunnerData, ScheduleGroup> m_jobGroups = new();

        /// <summary>
        /// The time of the scheduled run that a notification was shown for, by backup ID,
        /// so each run is announced once. Only used by the scheduler thread.
        /// </summary>
        private readonly Dictionary<string, DateTime> m_announcedRuns = new Dictionary<string, DateTime>();

        /// <summary>
        /// Returns the current power source
        /// </summary>
        private readonly Func<Library.Utility.Power.PowerSupply.Source> m_getPowerSource;

        /// <summary>
        /// The IDs of the backups whose scheduled run was skipped on battery power,
        /// and that should run once the system is no longer on battery power.
        /// Only used by the scheduler thread.
        /// </summary>
        private readonly HashSet<string> m_skippedOnBattery = new HashSet<string>();

        /// <summary>
        /// Tells whether the connection is metered, or null if that is not known
        /// </summary>
        private readonly Func<bool?> m_isMeteredConnection;

        /// <summary>
        /// The IDs of the backups whose scheduled run was postponed while the connection was metered,
        /// and that run once it is no longer metered. Only used by the scheduler thread.
        /// </summary>
        private readonly HashSet<string> m_postponedOnMetered = new HashSet<string>();

        /// <summary>
        /// Tells whether the computer has no network connection, or null if that is not known
        /// </summary>
        private readonly Func<bool?> m_isOffline;

        /// <summary>
        /// The IDs of the backups whose scheduled run was postponed while the computer had no network connection,
        /// and that run once it is connected again. Only used by the scheduler thread.
        /// </summary>
        private readonly HashSet<string> m_postponedWhileOffline = new HashSet<string>();

        /// <summary>
        /// Tells whether the local folder of a backup can be reached, from its destination and options
        /// </summary>
        private readonly Func<string, IReadOnlyDictionary<string, string?>, bool> m_isDestinationAvailable;

        /// <summary>
        /// Whether the destination of each backup that runs when it is connected was available when it was
        /// last checked. A backup runs when its destination goes from not available to available.
        /// Only used by the scheduler thread.
        /// </summary>
        private readonly Dictionary<string, bool> m_destinationAvailable = new Dictionary<string, bool>();

        /// <summary>
        /// The IDs of the backups whose scheduled run was postponed because their destination was not
        /// available, and that run once it is. Only used by the scheduler thread.
        /// </summary>
        private readonly HashSet<string> m_postponedUntilConnected = new HashSet<string>();

        /// <summary>
        /// When the destinations are checked next. Only used by the scheduler thread.
        /// </summary>
        private DateTime m_nextDestinationCheck = DateTime.MinValue;

        /// <summary>
        /// Whether a backup waited for its destination at the last check. Only used by the scheduler thread.
        /// </summary>
        private bool m_watchingDestinations;

        /// <summary>
        /// Constructs a new scheduler
        /// </summary>
        /// <param name="connection">The data connection</param>
        /// <param name="queueRunnerService">The queue runner service</param>
        /// <param name="getPowerSource">Returns the current power source; defaults to <see cref="Library.Utility.Power.PowerSupply.GetSource"/></param>
        /// <param name="isDestinationAvailable">Tells whether a local destination can be reached; defaults to <see cref="DestinationAvailability.IsAvailable"/></param>
        /// <param name="isMeteredConnection">Tells whether the connection is metered; defaults to <see cref="MeteredConnection.IsMetered"/></param>
        /// <param name="isOffline">Tells whether the computer has no network connection; defaults to <see cref="MeteredConnection.IsOffline"/></param>
        public Scheduler(Connection connection, IQueueRunnerService queueRunnerService, Func<Library.Utility.Power.PowerSupply.Source>? getPowerSource = null, Func<string, IReadOnlyDictionary<string, string?>, bool>? isDestinationAvailable = null, Func<bool?>? isMeteredConnection = null, Func<bool?>? isOffline = null)
        {
            m_isMeteredConnection = isMeteredConnection ?? MeteredConnection.IsMetered;
            m_isOffline = isOffline ?? MeteredConnection.IsOffline;
            m_dataConnection = connection;
            m_queueRunnerService = queueRunnerService;
            m_getPowerSource = getPowerSource ?? Library.Utility.Power.PowerSupply.GetSource;
            m_isDestinationAvailable = isDestinationAvailable ?? ((url, options) => DestinationAvailability.IsAvailable(url, options));
            m_thread = new Thread(new ThreadStart(Runner));
            m_schedule = [];
            m_terminate = false;
            m_event = new AutoResetEvent(false);
            m_updateTasks = new Dictionary<Runner.IRunnerData, Tuple<ISchedule, DateTime, DateTime>>();
            m_thread.IsBackground = true;
            m_thread.Name = "TaskScheduler";
        }

        public IList<Tuple<string, DateTime>> GetProposedSchedule()
        {
            // Disabled backups are skipped when their schedule fires, so they have no upcoming run
            var disabled = m_dataConnection.GetDisabledBackupIDs();
            var result = new List<Tuple<string, DateTime>>();
            var listed = new HashSet<string>();

            // A schedule for tags runs every backup with one of them. A backup that more than one
            // schedule runs is listed once, with the earliest run.
            foreach (var n in this.Schedule.OrderBy(x => x.Key))
                foreach (var id in m_dataConnection.GetBackupIDsForTags(n.Value.Tags).Select(x => x.ToString()))
                    if (!disabled.Contains(id) && listed.Add(id))
                        result.Add(new Tuple<string, DateTime>(id, n.Key));

            return result;
        }

        /// <summary>
        /// Skips the next scheduled run of a backup, so it next runs at the slot after that one.
        /// The new start time is stored with the schedule, so the skip survives a restart.
        /// A run that is already queued is not removed.
        /// </summary>
        /// <param name="backupId">The ID of the backup</param>
        /// <returns>The new next run time, or <c>null</c> if the backup has no repeating schedule</returns>
        public DateTime? SkipNextRun(string backupId)
        {
            var scheduleId = m_dataConnection.GetScheduleIDsFromTags(["ID=" + backupId]);
            var sc = scheduleId.Length == 0 ? null : m_dataConnection.GetSchedule(scheduleId.First());
            if (sc == null || string.IsNullOrEmpty(sc.Repeat))
                return null;

            var timeZoneInfo = m_dataConnection.ApplicationSettings.Timezone;
            var now = DateTime.UtcNow;
            var fingerprint = GetScheduleFingerprint(sc);
            var slot = ScheduleClock.GetSlot(sc, timeZoneInfo);

            lock (m_lock)
            {
                // The scheduler moves past the stored time once a run is queued, so prefer the time it holds
                DateTime upcoming;
                var cached = (m_schedule ?? []).Where(x => x.Value.ID == sc.ID && GetScheduleFingerprint(x.Value) == fingerprint).ToArray();
                if (cached.Length > 0)
                    upcoming = cached[0].Key;
                else
                {
                    var last = sc.LastRun > now ? now : sc.LastRun;
                    upcoming = GetNextValidTime(new DateTime(sc.Time.Ticks, DateTimeKind.Utc), last, sc.Repeat, sc.AllowedDays, timeZoneInfo, slot);
                }

                // An overdue run that has not been queued yet is skipped as well
                var next = GetNextValidTime(upcoming,
                    new DateTime(Math.Max(now.AddSeconds(1).Ticks, upcoming.AddSeconds(1).Ticks), DateTimeKind.Utc),
                    sc.Repeat, sc.AllowedDays, timeZoneInfo, slot);

                ScheduleClock.SetNextTime(sc, next, timeZoneInfo);

                // A queued run stores its next time when it finishes, which must not undo the skip
                foreach (var t in m_updateTasks.Where(x => x.Value.Item1.ID == sc.ID).ToArray())
                    m_updateTasks[t.Key] = Tuple.Create(t.Value.Item1, next > t.Value.Item2 ? next : t.Value.Item2, t.Value.Item3);

                // Saving the schedule pushes the status to clients before the scheduler makes its next pass,
                // so the proposed schedule must already show the new time
                m_schedule = (m_schedule ?? [])
                    .Where(x => x.Value.ID != sc.ID)
                    .Append(new KeyValuePair<DateTime, ISchedule>(next, sc))
                    .OrderBy(x => x.Key)
                    .ToArray();

                // A pass that read the schedules before the save would set the old time again
                m_skippedRuns[sc.ID] = new SkippedRun(sc, next, null);
            }

            BeforeSkipSaved?.Invoke();

            try
            {
                m_dataConnection.AddOrUpdateSchedule(sc);
            }
            catch
            {
                lock (m_lock)
                    m_skippedRuns.Remove(sc.ID);
                throw;
            }

            lock (m_lock)
                m_skippedRuns[sc.ID] = new SkippedRun(sc, sc.Time, m_scheduleReads);

            Reschedule();
            return sc.Time;
        }

        /// <summary>
        /// Forces the scheduler to re-evaluate the order. 
        /// Call this method if something changes
        /// </summary>
        public void Reschedule()
        {
            if (!m_thread.IsAlive && !m_terminate)
                m_thread.Start();
            m_event.Set();
        }

        /// <summary>
        /// A snapshot copy of the current schedule list
        /// </summary>
        public List<KeyValuePair<DateTime, ISchedule>> Schedule
        {
            get
            {
                lock (m_lock)
                    return (m_schedule ?? []).ToList();
            }
        }

        /// <summary>
        /// Terminates the thread. Any items still in queue will be removed
        /// </summary>
        /// <param name="wait">True if the call should block until the thread has exited, false otherwise</param>
        public void Terminate(bool wait)
        {
            m_terminate = true;
            m_event.Set();

            if (wait)
            {
                try
                {
                    m_thread.Join();
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// Returns the next valid date, given the start and the interval
        /// </summary>
        /// <param name="basetime">The base time</param>
        /// <param name="firstdate">The first allowed date</param>
        /// <param name="repetition">The repetition interval</param>
        /// <param name="allowedDays">The days the backup is allowed to run</param>
        /// <param name="timeZoneInfo">The time zone of the schedule</param>
        /// <returns>The next valid date, or throws an exception if no such date can be found</returns>
        public static DateTime GetNextValidTime(DateTime basetime, DateTime firstdate, string repetition,
            DayOfWeek[]? allowedDays, TimeZoneInfo timeZoneInfo)
            => GetNextValidTime(basetime, firstdate, repetition, allowedDays, timeZoneInfo, null);

        /// <summary>
        /// Returns the next valid date, given the start and the interval
        /// </summary>
        /// <param name="basetime">The base time</param>
        /// <param name="firstdate">The first allowed date</param>
        /// <param name="repetition">The repetition interval</param>
        /// <param name="allowedDays">The days the backup is allowed to run</param>
        /// <param name="timeZoneInfo">The time zone of the schedule</param>
        /// <param name="slot">The slot of the schedule, as the base time may have been moved from it, or <c>null</c> to use the base time</param>
        /// <returns>The next valid date, or throws an exception if no such date can be found</returns>
        private static DateTime GetNextValidTime(DateTime basetime, DateTime firstdate, string repetition,
            DayOfWeek[]? allowedDays, TimeZoneInfo timeZoneInfo, ScheduleSlot? slot)
        {
            var res = basetime;
            var ts = Timeparser.ParseTimeSpan(repetition);

            // Days are added on the clock, so a run that is moved because its
            // time does not exist does not move the runs after it
            (DateTime ClockTime, int Day)? planned = null;
            void Advance(string interval)
            {
                if (ScheduleClock.KeepsTimeOfDay(interval))
                {
                    var (clockTime, day) = planned ?? ScheduleClock.ToClock(res, slot, timeZoneInfo);
                    clockTime = ScheduleClock.Add(clockTime, ref day, interval);
                    planned = (clockTime, day);
                    res = ScheduleClock.ToUtc(clockTime, timeZoneInfo);
                }
                else
                {
                    planned = null;
                    res = Timeparser.DSTAwareParseTimeInterval(interval, res, timeZoneInfo);
                }
            }

            var i = 50000;
            while (res < firstdate && i-- > 0)
                Advance(repetition);

            // If we arrived somewhere after the first allowed date
            if (res >= firstdate)
            {
                if (ts.TotalDays >= 1)
                {
                    // We jump in days, so we pick the first valid day after firstdate.
                    // The skipped days must keep the local time of day, as daylight saving
                    // time changes on a Sunday, which a weekday-only schedule skips over
                    for (var n = 0; n < 8; n++)
                        if (IsDateAllowed(res, allowedDays, timeZoneInfo))
                            break;
                        else
                            Advance("1D");
                }
                else
                {
                    // We jump less than a day, so we keep adding the repetition until
                    // we hit a valid day
                    i = 50000;
                    while (!IsDateAllowed(res, allowedDays, timeZoneInfo) && i-- > 0)
                        Advance(repetition);
                }
            }

            if (!IsDateAllowed(res, allowedDays, timeZoneInfo) || res < firstdate)
            {
                StringBuilder sb = new StringBuilder();
                if (allowedDays != null)
                    foreach (DayOfWeek w in allowedDays)
                    {
                        if (sb.Length != 0)
                            sb.Append(", ");
                        sb.Append(w.ToString());
                    }

                throw new Exception(Strings.Scheduler.InvalidTimeSetupError(basetime, repetition, sb.ToString()));
            }

            return res;
        }

        /// <summary>
        /// Checks if a backup is still covered by a repeating schedule
        /// </summary>
        /// <param name="backupId">The ID of the backup</param>
        /// <returns><c>true</c> if a schedule still runs the backup</returns>
        private bool IsScheduled(string backupId)
            => m_dataConnection.Schedules
                .Where(sc => !string.IsNullOrEmpty(sc.Repeat))
                .Any(sc => m_dataConnection.GetBackupIDsForTags(sc.Tags).Any(id => id.ToString() == backupId));

        /// <summary>
        /// Checks if a scheduled run comes too soon after the last completed run of the backup,
        /// as limited by the min-time-between-scheduled-runs option
        /// </summary>
        /// <param name="backup">The backup to check</param>
        /// <param name="options">The options that apply to the backup</param>
        /// <param name="now">The current time, in UTC</param>
        /// <param name="lastFinished">The time the last completed run finished, if any</param>
        /// <param name="minTime">The minimum time between runs, if the option is set to a valid value</param>
        /// <returns><c>true</c> if the scheduled run should be skipped</returns>
        private static bool IsTooSoonAfterLastRun(IBackup backup, Dictionary<string, string?> options, DateTime now, out DateTime lastFinished, out TimeSpan? minTime)
        {
            lastFinished = default;
            minTime = null;
            try
            {
                options.TryGetValue(MIN_TIME_BETWEEN_SCHEDULED_RUNS_OPTION, out var minTimeValue);
                if (!string.IsNullOrWhiteSpace(minTimeValue))
                    minTime = Timeparser.ParseTimeSpan(minTimeValue);
            }
            catch
            {
                // An invalid value must not stop the scheduler; the run goes ahead and its option validation reports it.
                // The value is not logged, as option values can hold secrets.
                Library.Logging.Log.WriteWarningMessage(LOGTAG,
                    "InvalidMinTimeBetweenScheduledRuns", null,
                    "Ignoring the min-time-between-scheduled-runs option for backup {0} because its value is not a valid timespan.",
                    backup.Name);
                return false;
            }

            if (minTime == null || minTime.Value <= TimeSpan.Zero)
                return false;

            if (backup.Metadata == null
                || !backup.Metadata.TryGetValue(Serialization.LastRunMetadata.FinishedKey(backup.OperationType), out var value)
                || !Utility.TryDeserializeDateTime(value, out lastFinished))
                return false;

            return now - lastFinished.ToUniversalTime() < minTime.Value;
        }

        /// <summary>
        /// Shows a notification for each backup of a schedule that has the notify-before-scheduled-run option,
        /// once the next run is closer than the time the option sets. Each run is announced once.
        /// </summary>
        /// <param name="schedule">The schedule</param>
        /// <param name="nextRun">The time of the next run of the schedule, in UTC</param>
        /// <param name="timeZoneInfo">The time zone the schedule uses, for the time in the notification</param>
        /// <param name="nextNotice">The earliest time a notification is due later; lowered by this call</param>
        private void AnnounceUpcomingRun(ISchedule schedule, DateTime nextRun, TimeZoneInfo timeZoneInfo, ref DateTime nextNotice)
        {
            var now = DateTime.UtcNow;
            foreach (var id in m_dataConnection.GetBackupIDsForTags(schedule.Tags).Distinct().Select(x => x.ToString()))
            {
                var entry = m_dataConnection.GetBackup(id);
                if (entry == null || !entry.Enabled)
                    continue;

                var options = Server.Runner.GetCommonOptions(m_dataConnection);
                Server.Runner.ApplyOptions(m_dataConnection, entry, options, false, out var _);
                options.TryGetValue(NOTIFY_BEFORE_SCHEDULED_RUN_OPTION, out var value);
                if (string.IsNullOrWhiteSpace(value))
                    continue;

                TimeSpan lead;
                try
                {
                    lead = Timeparser.ParseTimeSpan(value);
                }
                catch
                {
                    // The value is not logged, as option values can hold secrets; the warning is written once per run
                    if (!m_announcedRuns.TryGetValue(entry.ID!, out var warned) || warned != nextRun) // A stored backup has an ID
                    {
                        m_announcedRuns[entry.ID!] = nextRun; // A stored backup has an ID
                        Library.Logging.Log.WriteWarningMessage(LOGTAG,
                            "InvalidNotifyBeforeScheduledRun", null,
                            "Ignoring the notify-before-scheduled-run option for backup {0} because its value is not a valid timespan.",
                            entry.Name);
                    }
                    continue;
                }

                if (lead <= TimeSpan.Zero)
                    continue;

                var noticeTime = nextRun - lead;
                if (noticeTime > now)
                {
                    if (noticeTime < nextNotice)
                        nextNotice = noticeTime;
                    continue;
                }

                if (m_announcedRuns.TryGetValue(entry.ID!, out var announced) && announced == nextRun) // A stored backup has an ID
                    continue;
                m_announcedRuns[entry.ID!] = nextRun; // A stored backup has an ID

                var localTime = TimeZoneInfo.ConvertTimeFromUtc(nextRun, timeZoneInfo);
                // A notification for an earlier run of the same backup is replaced, so they do not pile up
                m_dataConnection.RegisterNotification(
                    Serialization.NotificationType.Information,
                    "Scheduled backup starts soon",
                    $"The backup {entry.Name} is scheduled to start at {localTime:g}.",
                    null,
                    entry.ID,
                    "",
                    null,
                    UPCOMING_SCHEDULED_RUN_MESSAGE_ID,
                    LOGTAG,
                    (n, existing) => existing.FirstOrDefault(x => x.BackupID == n.BackupID && x.MessageID == n.MessageID) ?? n);
            }
        }

        /// <summary>
        /// Thrown when a queued scheduled run is about to start, but its backup is no longer scheduled
        /// </summary>
        /// <param name="backupId">The ID of the backup</param>
        public sealed class RunNoLongerScheduledException(string backupId)
            : Exception($"The scheduled run of backup {backupId} was skipped, as the backup is no longer scheduled");

        /// <summary>
        /// Counts a run of a group as finished
        /// </summary>
        /// <param name="task">The run</param>
        /// <returns>The run whose times are set on the schedule now: the run itself when
        /// it has no group, the last run of the group when every run of it has finished, or null</returns>
        private Runner.IRunnerData? FinishGroupRun(Runner.IRunnerData task)
        {
            if (!m_jobGroups.Remove(task, out var group))
                return task;

            group.Remaining--;
            return group.Remaining > 0 ? null : group.LastJob;
        }

        private Task OnCompletedAsync(Runner.IRunnerData task)
        {
            Tuple<ISchedule, DateTime, DateTime>? t = null;
            lock (m_lock)
            {
                if (task != null)
                {
                    var saveFor = FinishGroupRun(task);
                    if (saveFor != null && m_updateTasks.TryGetValue(saveFor, out t))
                        m_updateTasks.Remove(saveFor);
                }
            }

            if (t != null)
                m_dataConnection.UpdateScheduleAfterRun(t.Item1, t.Item2, t.Item3);

            return Task.CompletedTask;
        }

        private Task OnStartingWorkAsync(Runner.IRunnerData task)
        {
            if (task is null)
                return Task.CompletedTask;

            // A run can wait in the queue, as it does while the server is paused after a start;
            // if the schedule of the backup was removed meanwhile, the run is no longer wanted
            if (task.BackupID != null && !IsScheduled(task.BackupID))
            {
                Tuple<ISchedule, DateTime, DateTime>? t = null;
                lock (m_lock)
                {
                    // This run does not count for the schedule, but the group it belongs to may now be done.
                    // The times stay until then, as this can be the run that holds them for the others.
                    var othersStarted = m_jobGroups.TryGetValue(task, out var group) && group.HasStarted;
                    var saveFor = FinishGroupRun(task);
                    if (saveFor != null && m_updateTasks.Remove(saveFor, out var times) && othersStarted)
                        t = times;
                }

                if (t != null)
                    m_dataConnection.UpdateScheduleAfterRun(t.Item1, t.Item2, t.Item3);

                throw new RunNoLongerScheduledException(task.BackupID);
            }

            lock (m_lock)
            {
                if (m_jobGroups.TryGetValue(task, out var group))
                    group.HasStarted = true;

                if (m_updateTasks.TryGetValue(task, out var scheduleInfo))
                {
                    // Item2 is the scheduled start time (Time in the Schedule table).
                    // Item3 is the actual start time (LastRun in the Schedule table).
                    m_updateTasks[task] = Tuple.Create(scheduleInfo.Item1, scheduleInfo.Item2, DateTime.UtcNow);
                }
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Creates the task that runs a backup, unless the backup must not be queued now:
        /// it is already queued or running, it is disabled, it does not run on battery power, or,
        /// for a scheduled run, it was missed, its last run finished too recently, or its destination is not connected
        /// </summary>
        /// <param name="entry">The backup to run</param>
        /// <param name="taskOptions">The extra options for the run, or <c>null</c> if there are none</param>
        /// <param name="scheduledRun">If the run comes from the schedule of the backup, so --min-time-between-scheduled-runs applies
        /// and a run skipped on battery power is recorded for --run-skipped-on-ac-power, and a run postponed for --postpone-until-destination-connected</param>
        /// <param name="dueTime">The time the scheduled run was due, so --skip-missed-scheduled-backups applies, or <c>null</c> if it is not a scheduled run</param>
        /// <returns>The task to queue, or <c>null</c> if the backup must not be queued</returns>
        private Runner.IRunnerData? TryCreateBackupTask(IBackup entry, Dictionary<string, string?>? taskOptions, bool scheduledRun = false, DateTime? dueTime = null)
        {
            //See if it is already queued
            if (GetQueuedBackupIDs().Any(x => x == entry.ID))
                return null;

            if (!entry.Enabled)
            {
                // The schedule still advances, so the backup resumes at its next slot once enabled
                Library.Logging.Log.WriteInformationMessage(LOGTAG,
                    "BackupDisabled",
                    "Skipping scheduled run of backup {0} because it is disabled.", entry.Name);
                return null;
            }

            var options = Server.Runner.GetCommonOptions(m_dataConnection);
            Server.Runner.ApplyOptions(m_dataConnection, entry, options, false, out var _);
            if (Utility.ParseBoolOption(options, DISABLE_ON_BATTERY_OPTION) &&
                (m_getPowerSource() ==
                 Library.Utility.Power.PowerSupply.Source.Battery))
            {
                Library.Logging.Log.WriteInformationMessage(LOGTAG,
                    "BackupDisabledOnBattery",
                    "Scheduled backup disabled while on battery power.");
                // The set is only used by the scheduler thread, so only scheduled runs are recorded
                if (scheduledRun && Utility.ParseBoolOption(options, RUN_SKIPPED_ON_AC_POWER_OPTION))
                    m_skippedOnBattery.Add(entry.ID!); // A stored backup has an ID
                return null;
            }

            if (scheduledRun && TryPostponeForConnection(entry, options))
                return null;

            if (dueTime is DateTime due && Utility.ParseBoolOption(options, SKIP_MISSED_SCHEDULED_BACKUPS_OPTION) && due < DateTime.UtcNow - MissedRunTolerance)
            {
                // The schedule still advances, so the backup runs at its next slot
                Library.Logging.Log.WriteInformationMessage(LOGTAG,
                    "SkippedMissedScheduledBackup",
                    "Skipping the missed scheduled run of backup {0} that was due at {1}.",
                    entry.Name, due.ToLocalTime());
                return null;
            }

            if (scheduledRun && IsTooSoonAfterLastRun(entry, options, DateTime.UtcNow, out var lastFinished, out var minTime))
            {
                // The schedule still advances, so the backup runs at the next slot that is far enough away
                Library.Logging.Log.WriteInformationMessage(LOGTAG,
                    "BackupSkippedTooSoonAfterLastRun",
                    "Skipping scheduled run of backup {0} because its last run finished at {1}, less than {2} ago.",
                    entry.Name, lastFinished, minTime);
                return null;
            }

            // Only a local folder can be found missing before the run; the run fails as before without the option
            if (scheduledRun && Utility.ParseBoolOption(options, POSTPONE_UNTIL_DESTINATION_CONNECTED_OPTION)
                && DestinationAvailability.IsLocalFolder(entry.TargetURL) && !IsDestinationAvailable(entry, options))
            {
                Library.Logging.Log.WriteInformationMessage(LOGTAG,
                    "BackupPostponedUntilDestinationConnected",
                    "Postponing scheduled run of backup {0} until its destination is connected.", entry.Name);
                m_postponedUntilConnected.Add(entry.ID!); // A stored backup has an ID
                return null;
            }

            // This run replaces a run that was skipped on battery power, postponed on a metered connection,
            // postponed while offline or postponed until the destination is connected
            if (scheduledRun)
            {
                m_skippedOnBattery.Remove(entry.ID!); // A stored backup has an ID
                m_postponedUntilConnected.Remove(entry.ID!); // A stored backup has an ID
                m_postponedOnMetered.Remove(entry.ID!); // A stored backup has an ID
                m_postponedWhileOffline.Remove(entry.ID!); // A stored backup has an ID
            }

            return Server.Runner.CreateTask(Serialization.DuplicatiOperation.BackupOrSync, entry, taskOptions);
        }

        /// <summary>
        /// Queues the backups that are set to run after a backup, when a run of that backup has finished.
        /// This is called from the task queue between two tasks, so it never throws.
        /// </summary>
        /// <param name="result">The result of the task that finished</param>
        public void OnTaskCompleted(CachedTaskResult result)
        {
            try
            {
                // Only a backup run that took place can start other backups
                if (result.Operation != Serialization.DuplicatiOperation.BackupOrSync || result.BackupId == null || result.Skipped)
                    return;

                var succeeded = result.Exception == null
                    && result.Summary != null
                    && !result.Summary.Interrupted
                    && result.Summary.ParsedResult is Library.Interface.ParsedResultType.Success or Library.Interface.ParsedResultType.Warning;

                foreach (var id in m_dataConnection.GetBackupIDsRunningAfter(result.BackupId))
                {
                    var entry = m_dataConnection.GetBackup(id);
                    if (entry == null)
                        continue;

                    if (!succeeded && entry.RunAfterCondition != Serialization.RunAfterCondition.Always)
                    {
                        Library.Logging.Log.WriteInformationMessage(LOGTAG,
                            "RunAfterSkipped",
                            "Not running backup {0} after backup {1}, because that run did not complete successfully.", entry.Name, result.BackupId);
                        continue;
                    }

                    var job = TryCreateBackupTask(entry, null);
                    if (job == null)
                        continue;

                    Library.Logging.Log.WriteInformationMessage(LOGTAG,
                        "RunAfterQueued",
                        "Queueing backup {0} to run after backup {1}.", entry.Name, result.BackupId);
                    m_queueRunnerService.AddTask(job);
                }
            }
            catch (Exception ex)
            {
                Library.Logging.Log.WriteErrorMessage(LOGTAG, "RunAfterFailed", ex,
                    "Failed to queue the backups that run after backup {0}", result.BackupId);
            }
        }

        /// <summary>
        /// Returns a fingerprint of the schedule fields that determine the next run time.
        /// The cached next-run computed by <see cref="Runner"/> is invalidated when this
        /// changes, so that editing the time, the repetition interval or the allowed
        /// weekdays all cause the next run to be recomputed.
        /// </summary>
        /// <param name="schedule">The schedule to compute the fingerprint for</param>
        /// <returns>The fingerprint of the schedule</returns>
        public static string GetScheduleFingerprint(ISchedule schedule)
        {
            // Fold the days into a bitmask so ordering and duplicates do not matter
            var daysMask = 0;
            if (schedule.AllowedDays != null)
                foreach (var d in schedule.AllowedDays)
                    daysMask |= 1 << (int)d;

            return FormattableString.Invariant($"{schedule.Time.Ticks}:{daysMask}:{schedule.Repeat}");
        }

        /// <summary>
        /// Returns the IDs of the backups that are queued or running
        /// </summary>
        /// <returns>The IDs of the queued or running backups</returns>
        private IEnumerable<string?> GetQueuedBackupIDs()
        {
            var tmplst = from n in m_queueRunnerService.GetCurrentTasks()
                         where n.Operation == Serialization.DuplicatiOperation.BackupOrSync
                         select n.BackupID;
            var running = from n in m_queueRunnerService.GetActiveTasks()
                          where n.Operation == Serialization.DuplicatiOperation.BackupOrSync
                          select n.BackupID;
            return tmplst.Union(running);
        }

        /// <summary>
        /// Postpones a scheduled run while the computer is offline or the connection is metered,
        /// if the backup has the option for it
        /// </summary>
        /// <param name="entry">The backup to run</param>
        /// <param name="options">The options of the backup</param>
        /// <returns>True if the run is postponed</returns>
        private bool TryPostponeForConnection(IBackup entry, Dictionary<string, string?> options)
        {
            // A local folder does not use the connection, so it is not postponed
            if (DestinationAvailability.IsLocalFolder(entry.TargetURL))
                return false;

            if (Utility.ParseBoolOption(options, POSTPONE_WHILE_OFFLINE_OPTION) && m_isOffline() == true)
            {
                Library.Logging.Log.WriteInformationMessage(LOGTAG,
                    "BackupPostponedWhileOffline",
                    "Postponing scheduled run of backup {0} until the computer is connected to a network.", entry.Name);
                m_postponedWhileOffline.Add(entry.ID!); // A stored backup has an ID
                return true;
            }

            if (Utility.ParseBoolOption(options, POSTPONE_ON_METERED_CONNECTION_OPTION) && m_isMeteredConnection() == true)
            {
                Library.Logging.Log.WriteInformationMessage(LOGTAG,
                    "BackupPostponedOnMeteredConnection",
                    "Postponing scheduled run of backup {0} until the connection is no longer metered.", entry.Name);
                m_postponedOnMetered.Add(entry.ID!); // A stored backup has an ID
                return true;
            }

            return false;
        }

        /// <summary>
        /// Creates the task for a scheduled run that was postponed. The time of the next run is saved
        /// when it has finished, so the postponed run is not due again when the server restarts.
        /// </summary>
        /// <param name="entry">The backup to run</param>
        /// <returns>The task to queue</returns>
        private Runner.IRunnerData CreatePostponedRun(IBackup entry)
        {
            var job = Server.Runner.CreateTask(Serialization.DuplicatiOperation.BackupOrSync, entry, null);
            job.OnStarting = () => OnStartingWorkAsync(job);
            SaveNextRunWhenFinished(job, entry.ID!); // A stored backup has an ID
            return job;
        }

        /// <summary>
        /// Makes a run that stands in for a scheduled run save the time of the next run when it has
        /// finished. Until then the scheduled run is still due when the server restarts, as the queue
        /// is not kept.
        /// </summary>
        /// <param name="job">The run</param>
        /// <param name="backupId">The ID of the backup</param>
        private void SaveNextRunWhenFinished(Runner.IRunnerData job, string backupId)
        {
            job.OnFinished = (_) => OnCompletedAsync(job);

            // A slot that comes due while the run is queued or active moves this time on
            var next = FindNextRun(backupId);
            if (next != null)
                lock (m_lock)
                    m_updateTasks[job] = Tuple.Create(next.Value.Schedule, next.Value.Time, DateTime.UtcNow);
        }

        /// <summary>
        /// Finds the next run of a backup in the schedule that is only for that backup
        /// </summary>
        /// <param name="backupId">The ID of the backup</param>
        /// <returns>The schedule and the time of its next run, which is later than now, or <c>null</c> if there is none</returns>
        private (ISchedule Schedule, DateTime Time)? FindNextRun(string backupId)
        {
            try
            {
                var scheduleIds = m_dataConnection.GetScheduleIDsFromTags(["ID=" + backupId]);
                if (scheduleIds.Length == 0)
                    return null;

                // The proposed schedule is set at the end of a pass, so during the first pass it is empty
                var cached = Schedule.Where(x => scheduleIds.Contains(x.Value.ID)).ToArray();
                var schedule = cached.Length > 0 ? cached[0].Value : m_dataConnection.GetSchedule(scheduleIds[0]);
                if (schedule == null || string.IsNullOrEmpty(schedule.Repeat))
                    return null;

                var time = cached.Length > 0 ? cached[0].Key : new DateTime(schedule.Time.Ticks, DateTimeKind.Utc);

                // For a schedule that came due in the current pass, the time is still the one that has passed
                var now = DateTime.UtcNow;
                if (time <= now)
                {
                    var timeZoneInfo = m_dataConnection.ApplicationSettings.Timezone;
                    time = GetNextValidTime(time,
                        new DateTime(Math.Max(now.AddSeconds(1).Ticks, time.AddSeconds(1).Ticks), DateTimeKind.Utc),
                        schedule.Repeat, schedule.AllowedDays, timeZoneInfo, ScheduleClock.GetSlot(schedule, timeZoneInfo));
                }

                return (schedule, time);
            }
            catch (Exception ex)
            {
                Library.Logging.Log.WriteWarningMessage(LOGTAG, "FindNextRunFailed", ex, "Failed to find the next scheduled run of backup {0}", backupId);
                return null;
            }
        }

        /// <summary>
        /// Saves the time of the next run after a run that did not take place. No run will save it,
        /// and without it the old time is due again when the server restarts.
        /// </summary>
        /// <param name="schedule">The schedule</param>
        /// <param name="nextTime">The time of the next run</param>
        private void SaveNextTime(ISchedule schedule, DateTime nextTime)
        {
            try
            {
                var now = DateTime.UtcNow;
                m_dataConnection.UpdateScheduleAfterRun(schedule, nextTime, schedule.LastRun > now ? now : schedule.LastRun);
            }
            catch (Exception ex)
            {
                Library.Logging.Log.WriteWarningMessage(LOGTAG, "SaveNextRunFailed", ex, "Failed to save the time of the next run after a scheduled run that did not take place");
            }
        }

        /// <summary>
        /// Moves the time that the queued and active runs of a schedule save when they finish, after a
        /// slot of the schedule was passed over. They would otherwise save a time that has passed,
        /// and the backup would run once more when the server restarts.
        /// </summary>
        /// <param name="schedule">The schedule</param>
        /// <param name="nextTime">The time of the next run</param>
        /// <returns><c>true</c> if a run of the schedule will save the time</returns>
        private bool MoveNextTimeOfQueuedRuns(ISchedule schedule, DateTime nextTime)
        {
            lock (m_lock)
            {
                var runs = m_updateTasks.Where(x => x.Value.Item1.ID == schedule.ID).ToArray();
                foreach (var t in runs)
                    if (nextTime > t.Value.Item2)
                        m_updateTasks[t.Key] = Tuple.Create(t.Value.Item1, nextTime, t.Value.Item3);

                return runs.Length > 0;
            }
        }

        /// <summary>
        /// Saves the time of the next run of a backup whose postponed run will not be started
        /// </summary>
        /// <param name="backupId">The ID of the backup</param>
        private void OnPostponedRunDropped(string backupId)
        {
            // It can also be postponed for another reason
            if (IsRunPostponed(backupId))
                return;

            var next = FindNextRun(backupId);
            if (next != null)
                SaveNextTime(next.Value.Schedule, next.Value.Time);
        }

        /// <summary>
        /// Checks if the scheduled run of a backup is postponed
        /// </summary>
        /// <param name="backupId">The ID of the backup</param>
        /// <returns><c>true</c> if the run is still to come</returns>
        private bool IsRunPostponed(string backupId)
            => m_skippedOnBattery.Contains(backupId)
                || m_postponedUntilConnected.Contains(backupId)
                || m_postponedOnMetered.Contains(backupId)
                || m_postponedWhileOffline.Contains(backupId);

        /// <summary>
        /// Queues the backups whose scheduled run was postponed on a metered connection,
        /// once the connection is no longer metered
        /// </summary>
        private void QueueRunsPostponedOnMetered()
            => QueueRunsPostponedForConnection(m_postponedOnMetered, m_isMeteredConnection, POSTPONE_ON_METERED_CONNECTION_OPTION,
                "RunningBackupPostponedOnMeteredConnection", "Running scheduled backup {0} that was postponed on a metered connection.");

        /// <summary>
        /// Queues the backups whose scheduled run was postponed while the computer had no network connection,
        /// once it is connected again
        /// </summary>
        private void QueueRunsPostponedWhileOffline()
            => QueueRunsPostponedForConnection(m_postponedWhileOffline, m_isOffline, POSTPONE_WHILE_OFFLINE_OPTION,
                "RunningBackupPostponedWhileOffline", "Running scheduled backup {0} that was postponed while the computer was offline.");

        /// <summary>
        /// Queues the backups whose scheduled run was postponed for the state of the connection,
        /// once the connection is no longer in that state
        /// </summary>
        /// <param name="postponed">The IDs of the postponed backups</param>
        /// <param name="isWaiting">Tells whether the connection is still in the state the runs wait for to end</param>
        /// <param name="option">The option that postponed the runs</param>
        /// <param name="logId">The log ID of the message for a run that is queued</param>
        /// <param name="message">The message for a run that is queued, with the backup name as its argument</param>
        private void QueueRunsPostponedForConnection(HashSet<string> postponed, Func<bool?> isWaiting, string option, string logId, string message)
        {
            if (postponed.Count == 0 || isWaiting() == true)
                return;

            var queued = GetQueuedBackupIDs().ToHashSet();
            foreach (var id in postponed.ToArray())
            {
                postponed.Remove(id);

                // Only one instance of a backup is kept in the queue
                if (queued.Contains(id))
                {
                    OnPostponedRunDropped(id);
                    continue;
                }

                // The backup is read again, so the run uses the current settings,
                // and is dropped if it was disabled, deleted or unscheduled meanwhile
                var entry = m_dataConnection.GetBackup(id);
                if (entry == null || !entry.Enabled || !IsScheduled(id))
                {
                    OnPostponedRunDropped(id);
                    continue;
                }

                var options = Server.Runner.GetCommonOptions(m_dataConnection);
                Server.Runner.ApplyOptions(m_dataConnection, entry, options, false, out var _);
                if (!Utility.ParseBoolOption(options, option))
                {
                    OnPostponedRunDropped(id);
                    continue;
                }

                // A backup with both options also waits for the other state of the connection to end,
                // such as a connection that is metered when the computer comes back online
                if (TryPostponeForConnection(entry, options))
                    continue;

                Library.Logging.Log.WriteInformationMessage(LOGTAG, logId, message, entry.Name);

                m_queueRunnerService.AddTask(CreatePostponedRun(entry));
            }
        }

        /// <summary>
        /// Queues the backups whose scheduled run was skipped on battery power,
        /// once the system is no longer on battery power
        /// </summary>
        private void QueueRunsSkippedOnBattery()
        {
            if (m_skippedOnBattery.Count == 0 ||
                m_getPowerSource() == Library.Utility.Power.PowerSupply.Source.Battery)
                return;

            var queued = GetQueuedBackupIDs().ToHashSet();
            foreach (var id in m_skippedOnBattery.ToArray())
            {
                m_skippedOnBattery.Remove(id);

                // Only one instance of a backup is kept in the queue
                if (queued.Contains(id))
                {
                    OnPostponedRunDropped(id);
                    continue;
                }

                // The backup is read again, so the run uses the current settings,
                // and is dropped if it was disabled, deleted or unscheduled meanwhile
                var entry = m_dataConnection.GetBackup(id);
                if (entry == null || !entry.Enabled || !IsScheduled(id))
                {
                    OnPostponedRunDropped(id);
                    continue;
                }

                var options = Server.Runner.GetCommonOptions(m_dataConnection);
                Server.Runner.ApplyOptions(m_dataConnection, entry, options, false, out var _);
                if (!Utility.ParseBoolOption(options, DISABLE_ON_BATTERY_OPTION) || !Utility.ParseBoolOption(options, RUN_SKIPPED_ON_AC_POWER_OPTION))
                {
                    OnPostponedRunDropped(id);
                    continue;
                }

                Library.Logging.Log.WriteInformationMessage(LOGTAG,
                    "RunningBackupSkippedOnBattery",
                    "Running scheduled backup {0} that was skipped on battery power.", entry.Name);

                m_queueRunnerService.AddTask(CreatePostponedRun(entry));
            }
        }

        /// <summary>
        /// Tells whether the local folder of a backup can be reached, treating a failed check as not available
        /// </summary>
        /// <param name="entry">The backup</param>
        /// <param name="options">The options of the backup</param>
        /// <returns>True if the folder can be reached</returns>
        private bool IsDestinationAvailable(IBackup entry, IReadOnlyDictionary<string, string?> options)
        {
            try
            {
                return m_isDestinationAvailable(entry.TargetURL, options);
            }
            catch (Exception ex)
            {
                Library.Logging.Log.WriteVerboseMessage(LOGTAG, "DestinationCheckFailed", ex, "Failed to check the destination of backup {0}", entry.Name);
                return false;
            }
        }

        /// <summary>
        /// Queues the backups whose scheduled run was postponed until their destination is connected,
        /// once the local folder they write to is available
        /// </summary>
        internal void QueueRunsPostponedUntilConnected()
        {
            if (m_postponedUntilConnected.Count == 0)
                return;

            var queued = GetQueuedBackupIDs().ToHashSet();
            foreach (var id in m_postponedUntilConnected.ToArray())
            {
                // The backup is read again, so the run uses the current settings,
                // and is dropped if it was disabled, deleted or unscheduled meanwhile
                var entry = m_dataConnection.GetBackup(id);
                if (entry == null || !entry.Enabled || !IsScheduled(id))
                {
                    m_postponedUntilConnected.Remove(id);
                    OnPostponedRunDropped(id);
                    continue;
                }

                var options = Server.Runner.GetCommonOptions(m_dataConnection);
                Server.Runner.ApplyOptions(m_dataConnection, entry, options, false, out var _);
                if (!Utility.ParseBoolOption(options, POSTPONE_UNTIL_DESTINATION_CONNECTED_OPTION) || !DestinationAvailability.IsLocalFolder(entry.TargetURL))
                {
                    m_postponedUntilConnected.Remove(id);
                    OnPostponedRunDropped(id);
                    continue;
                }

                if (!IsDestinationAvailable(entry, options))
                    continue;

                m_postponedUntilConnected.Remove(id);

                // The connection is now seen, so --run-when-destination-connected does not run the backup again for it
                if (m_destinationAvailable.ContainsKey(id))
                    m_destinationAvailable[id] = true;

                // Only one instance of a backup is kept in the queue
                if (queued.Contains(id))
                {
                    OnPostponedRunDropped(id);
                    continue;
                }

                Library.Logging.Log.WriteInformationMessage(LOGTAG,
                    "RunningBackupPostponedUntilDestinationConnected",
                    "Running scheduled backup {0} that was postponed until its destination was connected.", entry.Name);

                m_queueRunnerService.AddTask(CreatePostponedRun(entry));
                queued.Add(id);
            }
        }

        /// <summary>
        /// Queues the backups that run when their destination is connected, when the local folder they
        /// write to has become available since it was last checked. A destination that is available
        /// when it is first checked, such as when the server starts, does not start a backup.
        /// </summary>
        /// <returns>True if a backup is waiting for its destination, so the destinations are checked again soon</returns>
        internal bool QueueRunsOnConnectedDestinations()
        {
            var watched = new HashSet<string>();
            var queued = GetQueuedBackupIDs().ToHashSet();
            foreach (var listed in m_dataConnection.Backups)
            {
                if (!listed.Enabled || !DestinationAvailability.IsLocalFolder(listed.TargetURL))
                    continue;

                // The list does not hold the settings of the backups
                var entry = m_dataConnection.GetBackup(listed.ID!); // A stored backup has an ID
                if (entry == null)
                    continue;

                var options = Server.Runner.GetCommonOptions(m_dataConnection);
                Server.Runner.ApplyOptions(m_dataConnection, entry, options, false, out var _);
                if (!Utility.ParseBoolOption(options, RUN_WHEN_DESTINATION_CONNECTED_OPTION))
                    continue;

                watched.Add(entry.ID!); // A stored backup has an ID
                bool available;
                try
                {
                    available = m_isDestinationAvailable(entry.TargetURL, options);
                }
                catch (Exception ex)
                {
                    Library.Logging.Log.WriteVerboseMessage(LOGTAG, "DestinationCheckFailed", ex, "Failed to check the destination of backup {0}", entry.Name);
                    available = false;
                }

                var wasAvailable = m_destinationAvailable.TryGetValue(entry.ID!, out var before) ? before : (bool?)null; // A stored backup has an ID
                m_destinationAvailable[entry.ID!] = available; // A stored backup has an ID
                if (!available || wasAvailable != false || queued.Contains(entry.ID))
                    continue;

                Library.Logging.Log.WriteInformationMessage(LOGTAG,
                    "RunningBackupOnConnectedDestination",
                    "Running backup {0} as its destination was connected.", entry.Name);

                // Not a run of the schedule, so it does not check that the backup is still scheduled:
                // a backup that runs when its destination is connected often has no schedule
                var job = TryCreateBackupTask(entry, null);
                if (job == null)
                    continue;

                // This run replaces a scheduled run that was postponed until the destination is connected
                if (m_postponedUntilConnected.Remove(entry.ID!) && !IsRunPostponed(entry.ID!)) // A stored backup has an ID
                    SaveNextRunWhenFinished(job, entry.ID!);

                m_queueRunnerService.AddTask(job);
                queued.Add(entry.ID);
            }

            // Forget the backups that are no longer watched, so they start over if they are again
            foreach (var id in m_destinationAvailable.Keys.Where(x => !watched.Contains(x)).ToArray())
                m_destinationAvailable.Remove(id);

            return watched.Count > 0;
        }

        /// <summary>
        /// Writes an error about a schedule to the server log, once for each backup the schedule runs,
        /// as the log records the ID of a backup, and the ID of a schedule is not one
        /// </summary>
        /// <param name="schedule">The schedule</param>
        /// <param name="message">The message</param>
        /// <param name="ex">The exception</param>
        private void LogScheduleError(ISchedule schedule, string message, Exception ex)
        {
            long[] backupIds;
            try
            {
                backupIds = m_dataConnection.GetBackupIDsForTags(schedule.Tags);
            }
            catch
            {
                backupIds = [];
            }

            if (backupIds.Length == 0)
                m_dataConnection.LogError(null, message, ex);

            foreach (var id in backupIds)
                m_dataConnection.LogError(id.ToString(), message, ex);
        }

        /// <summary>
        /// The actual scheduling procedure
        /// </summary>
        private void Runner()
        {
            var scheduled = new Dictionary<long, KeyValuePair<string, DateTime>>();
            while (!m_terminate)
            {
                // The destinations are read once per interval, not on every pass: a pass that follows at
                // once, as after a change is saved, then reads the schedules as soon as before. A change
                // saved while a pass is between reading the schedules and setting them is overwritten by
                // what was read before it, until the next pass, so that time is kept short.
                var destinationCheckSkipped = DateTime.UtcNow < m_nextDestinationCheck;
                if (!destinationCheckSkipped)
                {
                    m_watchingDestinations = QueueRunsOnConnectedDestinations();
                    m_nextDestinationCheck = DateTime.UtcNow + DestinationCheckInterval;
                }

                //TODO: As this is executed repeatedly we should cache it
                // to avoid frequent db lookups

                //Determine schedule list
                var timeZoneInfo = m_dataConnection.ApplicationSettings.Timezone;
                long readNumber;
                lock (m_lock)
                    readNumber = ++m_scheduleReads;
                var lst = m_dataConnection.Schedules;
                AfterSchedulesRead?.Invoke();
                var nextNotice = DateTime.MaxValue;
                foreach (var sc in lst)
                {
                    if (!string.IsNullOrEmpty(sc.Repeat))
                    {
                        KeyValuePair<string, DateTime> startkey;

                        // The last run is applied on both paths so the timedrift recovery
                        // below also works on a cached entry; a last run in the future
                        // would otherwise keep the stale cached time until a restart
                        DateTime last = sc.LastRun;
                        DateTime start;
                        var scfingerprint = GetScheduleFingerprint(sc);
                        var slot = ScheduleClock.GetSlot(sc, timeZoneInfo);

                        if (!scheduled.TryGetValue(sc.ID, out startkey) || startkey.Key != scfingerprint)
                        {
                            start = new DateTime(sc.Time.Ticks, DateTimeKind.Utc);
                        }
                        else
                        {
                            start = startkey.Value;
                        }

                        try
                        {
                            // Recover from timedrift issues by overriding the dates if the last run date is in the future.
                            if (last > DateTime.UtcNow)
                            {
                                start = DateTime.UtcNow;
                                last = DateTime.UtcNow;
                            }

                            start = GetNextValidTime(start, last, sc.Repeat, sc.AllowedDays, timeZoneInfo, slot);
                        }
                        catch (Exception ex)
                        {
                            LogScheduleError(sc, "Scheduler failed to find next date", ex);
                        }

                        //If time is exceeded, run it now
                        if (start <= DateTime.UtcNow)
                        {
                            var collectedJobs = new List<(DateTime When, Server.Runner.IRunnerData Job)>();
                            var skippedIds = new List<string>();
                            //TODO: Cache this to avoid frequent lookups
                            foreach (var id in m_dataConnection.GetBackupIDsForTags(sc.Tags).Distinct()
                                         .Select(x => x.ToString()))
                            {
                                var entry = m_dataConnection.GetBackup(id);
                                if (entry == null)
                                    continue;

                                Dictionary<string, string?>? taskOptions = null;
                                try
                                {
                                    var nextRun = GetNextValidTime(start,
                                        new DateTime(
                                            Math.Max(DateTime.UtcNow.AddSeconds(1).Ticks, start.AddSeconds(1).Ticks),
                                            DateTimeKind.Utc), sc.Repeat, sc.AllowedDays, timeZoneInfo, slot);

                                    taskOptions = new Dictionary<string, string?>()
                                    { { "next-scheduled-run", Utility.SerializeDateTime(nextRun.ToUniversalTime()) } };
                                }
                                catch
                                {
                                }

                                var job = TryCreateBackupTask(entry, taskOptions, scheduledRun: true, dueTime: start);
                                if (job != null)
                                {
                                    job.OnStarting = () => OnStartingWorkAsync(job);
                                    job.OnFinished = (_) => OnCompletedAsync(job);
                                    collectedJobs.Add((start, job));
                                }
                                else
                                {
                                    skippedIds.Add(id);
                                }
                            }

                            // Calculate next time, by finding the first entry later than now
                            try
                            {
                                start = GetNextValidTime(start,
                                    new DateTime(
                                        Math.Max(DateTime.UtcNow.AddSeconds(1).Ticks, start.AddSeconds(1).Ticks),
                                        DateTimeKind.Utc), sc.Repeat, sc.AllowedDays, timeZoneInfo, slot);
                            }
                            catch (Exception ex)
                            {
                                LogScheduleError(sc, "Scheduler failed to find next date", ex);
                                continue;
                            }

                            var jobsToRun = collectedJobs.OrderBy(x => x.When)
                                                 .Select(x => x.Job)
                                                 .ToList();

                            var lastJob = jobsToRun.LastOrDefault();
                            if (lastJob != null)
                            {
                                lock (m_lock)
                                {
                                    // The actual last run time will be updated when the StartingWork event is raised.
                                    m_updateTasks[lastJob] =
                                        new Tuple<ISchedule, DateTime, DateTime>(sc, start, DateTime.UtcNow);

                                    // Runs for several backups can finish in any order when tasks run together
                                    if (jobsToRun.Count > 1)
                                    {
                                        var group = new ScheduleGroup(lastJob) { Remaining = jobsToRun.Count };
                                        foreach (var job in jobsToRun)
                                            m_jobGroups[job] = group;
                                    }
                                }
                            }
                            else if (skippedIds.Count > 0 && !skippedIds.Any(IsRunPostponed))
                            {
                                // The slot is passed over for good. A run of the schedule that is queued or active
                                // saves the new time when it finishes, with the time it started. Without such a run,
                                // as when the backup was started by hand, the time is saved now.
                                var savedByRun = MoveNextTimeOfQueuedRuns(sc, start);
                                if (!savedByRun || !skippedIds.Intersect(GetQueuedBackupIDs()).Any())
                                    SaveNextTime(sc, start);
                            }

                            foreach (var job in jobsToRun)
                                m_queueRunnerService.AddTask(job);

                            if (start < DateTime.UtcNow)
                            {
                                //TODO: Report this somehow
                                continue;
                            }
                        }

                        scheduled[sc.ID] = new KeyValuePair<string, DateTime>(scfingerprint, start);
                        AnnounceUpcomingRun(sc, start, timeZoneInfo, ref nextNotice);
                    }
                }

                QueueRunsSkippedOnBattery();
                QueueRunsPostponedUntilConnected();
                QueueRunsPostponedOnMetered();
                QueueRunsPostponedWhileOffline();

                var existing = lst.ToDictionary(x => x.ID);
                //Sort them, lock as we assign the m_schedule variable
                bool changed;
                lock (m_lock)
                {
                    var schedule = (from n in scheduled
                                    where existing.ContainsKey(n.Key)
                                    select new KeyValuePair<DateTime, ISchedule>(n.Value.Value, existing[n.Key])).ToList();

                    // A skip saved after this pass read the schedules keeps its new time, and the next pass reads it
                    foreach (var skipped in m_skippedRuns.Values.ToArray())
                    {
                        if (skipped.SavedBeforeRead.HasValue && readNumber > skipped.SavedBeforeRead.Value)
                        {
                            m_skippedRuns.Remove(skipped.Schedule.ID);
                            continue;
                        }

                        schedule.RemoveAll(x => x.Value.ID == skipped.Schedule.ID);
                        schedule.Add(new KeyValuePair<DateTime, ISchedule>(skipped.Next, skipped.Schedule));
                        m_event.Set();
                    }

                    var sorted = schedule.OrderBy(x => x.Key).ToArray();
                    changed = !sorted.Select(x => (x.Value.ID, x.Key)).SequenceEqual((m_schedule ?? []).Select(x => (x.Value.ID, x.Key)));
                    m_schedule = sorted;
                }
                AfterScheduleSet?.Invoke();
                if (changed)
                    ProposedScheduleChanged?.Invoke(this, EventArgs.Empty);

                // Remove unused entries                        
                foreach (var c in (from n in scheduled where !existing.ContainsKey(n.Key) select n.Key).ToArray())
                    scheduled.Remove(c);

                int waittime = 0;

                //Figure out a sensible amount of time to sleep the thread
                if (scheduled.Count > 0)
                {
                    //When is the next run scheduled?
                    TimeSpan nextrun = scheduled.Values.Min((x) => x.Value) - DateTime.UtcNow;
                    if (nextrun.TotalMilliseconds < 0)
                        continue;

                    //Don't sleep for more than 5 minutes
                    waittime = (int)Math.Min(nextrun.TotalMilliseconds, 60 * 1000 * 5);
                }
                else
                {
                    // TODO: This should be handled with events, instead of one wakeup per minute
                    //No tasks, check back later
                    waittime = 60 * 1000;
                }

                // Check the power source and the connection at least once a minute while a run is waiting for them
                if (m_skippedOnBattery.Count > 0 || m_postponedOnMetered.Count > 0 || m_postponedWhileOffline.Count > 0)
                    waittime = Math.Min(waittime, 60 * 1000);

                // Check the destinations of the postponed runs as often as the ones of the backups that run when connected
                if (m_postponedUntilConnected.Count > 0)
                    waittime = Math.Min(waittime, (int)DestinationCheckInterval.TotalMilliseconds);

                // Check the destinations of the backups that run when they are connected, and make the check
                // this pass skipped when it is due, as a backup saved meanwhile may wait for its destination
                if (m_watchingDestinations || destinationCheckSkipped)
                    waittime = Math.Min(waittime, (int)Math.Max(0, (m_nextDestinationCheck - DateTime.UtcNow).TotalMilliseconds));

                // Wake up when a notification before a scheduled run is due
                if (nextNotice != DateTime.MaxValue)
                    waittime = Math.Min(waittime, (int)Math.Max(0, (nextNotice - DateTime.UtcNow).TotalMilliseconds));

                //Waiting on the event, enables a wakeup call from termination
                // never use waittime = 0
                m_event.WaitOne(Math.Max(100, waittime), false);
            }
        }

        /// <summary>
        /// Returns true if the time is at an allowed weekday, false otherwise
        /// </summary>
        /// <param name="time">The time to evaluate</param>
        /// <param name="allowedDays">The allowed days</param>
        /// <param name="timeZoneInfo">The time zone info</param>
        /// <returns>True if the backup is allowed to run, false otherwise</returns>
        private static bool IsDateAllowed(DateTime time, DayOfWeek[]? allowedDays, TimeZoneInfo timeZoneInfo)
        {
            if (allowedDays == null || allowedDays.Length == 0)
                return true;

            var localTime = TimeZoneInfo.ConvertTimeFromUtc(time, timeZoneInfo);
            return Array.IndexOf(allowedDays, localTime.DayOfWeek) >= 0;
        }
    }
}