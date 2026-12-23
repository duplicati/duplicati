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
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Duplicati.Library.Interface;
using Duplicati.Library.IO;
using Duplicati.Library.Snapshots;
using Duplicati.Library.Utility;
using Duplicati.Server.Database;

namespace Duplicati.Server
{
    /// <summary>
    /// This class keeps track of the users modifications regarding
    /// throttling and pause/resume
    /// </summary>
    public class LiveControls : ILiveControls
    {
        /// <summary>
        /// Event that is activated the the live control state changes
        /// </summary>
        public sealed record LiveControlEvent
        {
            /// <summary>
            /// The new state of the live control
            /// </summary>
            public required LiveControlState State { get; init; }
            /// <summary>
            /// A value that indicates if the transfers are paused
            /// </summary>
            public required bool TransfersPaused { get; init; }
            /// <summary>
            /// The time when processing will resume, or zero if paused indefinitely
            /// </summary>
            public required DateTime WaitTimeExpiration { get; init; }
            /// <summary>
            /// A value that indicates that the pause is for the system being suspended. It ends
            /// when the system resumes rather than at <see cref="WaitTimeExpiration"/>.
            /// </summary>
            public bool PausedForSuspend { get; init; }
            /// <summary>
            /// A value that indicates that the pause is for a metered connection. It ends when the
            /// connection is no longer metered rather than at <see cref="WaitTimeExpiration"/>.
            /// </summary>
            public bool PausedForMeteredConnection { get; init; }
        }

        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Duplicati.Library.Logging.Log.LogTagFromType<LiveControls>();

        /// <summary>
        /// An callback that is activated when the pause state changes
        /// </summary>
        public Action<LiveControlEvent>? StateChanged;

        /// <summary>
        /// The possible states for the live control
        /// </summary>
        public enum LiveControlState
        {
            /// <summary>
            /// Indicates that the backups are running
            /// </summary>
            Running,
            /// <summary>
            /// Indicates that the backups are currently suspended
            /// </summary>
            Paused
        }

        /// <summary>
        /// The current control state
        /// </summary>
        private LiveControlState m_state;

        /// <summary>
        /// A value that indicates if the transfers are paused
        /// </summary>
        private bool m_transfersPaused = false;

        /// <summary>
        /// A value that indicates if the current pause state is caused by being suspended
        /// </summary>
        private bool m_pausedForSuspend = false;

        /// <summary>
        /// The time to pause for, used to ensure that a user set pause can override the suspend pause
        /// </summary>
        private DateTime m_suspendMinimumPause = new DateTime(0, DateTimeKind.Utc);

        /// <summary>
        /// Tells whether the connection is metered, or null if that is not known
        /// </summary>
        private readonly Func<bool?> m_isMeteredConnection;

        /// <summary>
        /// A value that indicates that the current pause was made because the connection became
        /// metered, so it ends when the connection is no longer metered. A pause or resume from
        /// elsewhere takes the pause over and clears it.
        /// </summary>
        private bool m_pausedForMeteredConnection = false;

        /// <summary>
        /// A value that indicates that the metered connection has been handled: the server was
        /// paused for it, or was resumed while it lasted. The server pauses when the connection
        /// becomes metered, not again while it stays metered.
        /// </summary>
        private bool m_meteredConnectionHandled = false;

        /// <summary>
        /// Gets the current state for the control
        /// </summary>
        public LiveControlState State { get { return m_state; } }

        /// <summary>
        /// Gets a value that indicates if the backups are running
        /// </summary>
        public bool IsPaused => State == LiveControlState.Paused;

        /// <summary>
        /// Gets a value that indicates if the transfers are paused
        /// </summary>
        public bool TransfersPaused => m_transfersPaused;

        /// <summary>
        /// The object that ensures concurrent operations
        /// </summary>
        private readonly object m_lock = new object();

        /// <summary>
        /// Handles one suspend or resume at a time. The suspend marks the pause as caused by the
        /// suspend only after the pause has been handled, which can outlast the time the system
        /// waits before it suspends; a resume that arrives meanwhile must wait for it, or it finds
        /// nothing to resume and the pause remains.
        /// </summary>
        private readonly object m_powerEventLock = new object();

        /// <summary>
        /// The timer that is activated after a pause period.
        /// </summary>
        private System.Threading.Timer m_waitTimer;

        /// <summary>
        /// The time that the current pause is expected to expire
        /// </summary>
        private DateTime m_waitTimeExpiration = new DateTime(0, DateTimeKind.Utc);

        /// <summary>
        /// The connection to use
        /// </summary>
        private readonly Connection m_connection;

        /// <summary>
        /// The power mode provider, if any
        /// </summary>
        private IPowerModeProvider? m_powerModeProvider;

        /// <summary>
        /// The current power mode provider
        /// </summary>
        private PowerModeProvider m_currentPowerModeProvider = PowerModeProvider.None;

        /// <summary>
        /// How often the pause schedule is checked
        /// </summary>
        private static readonly TimeSpan PauseScheduleInterval = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The timer that checks the pause schedule
        /// </summary>
        private System.Threading.Timer m_pauseScheduleTimer;

        /// <summary>
        /// The end of the pause schedule window that paused the server, or null when no window has
        /// started since the last one ended
        /// </summary>
        private DateTime? m_pauseScheduleEnd;

        /// <summary>
        /// The pause schedule that was last reported as not valid, so that it is reported once
        /// </summary>
        private string? m_reportedPauseSchedule;

        /// <summary>
        /// Constructs a new instance of the LiveControl
        /// </summary>
        /// <param name="connection">The connection to use</param>
        public LiveControls(Connection connection)
            : this(connection, null)
        {
        }

        /// <summary>
        /// Constructs a new instance of the LiveControl
        /// </summary>
        /// <param name="connection">The connection to use</param>
        /// <param name="isMeteredConnection">Tells whether the connection is metered; defaults to <see cref="MeteredConnection.IsMetered"/></param>
        internal LiveControls(Connection connection, Func<bool?>? isMeteredConnection)
        {
            m_connection = connection;
            m_isMeteredConnection = isMeteredConnection ?? MeteredConnection.IsMetered;
            Init();
        }

        /// <summary>
        /// Clamps the milliseconds to a valid range for the timer
        /// </summary>
        /// <param name="duration">The duration to clamp</param>
        /// <returns>The clamped milliseconds</returns>
        private static long ClampMilliseconds(TimeSpan duration)
        {
            if (duration.TotalMilliseconds < 100)
                return 100;
            if (duration > TimeSpan.FromHours(24))
                return (long)TimeSpan.FromHours(24).TotalMilliseconds;
            return (long)duration.TotalMilliseconds;
        }

        /// <summary>
        /// Constructs a new instance of the LiveControl
        /// </summary>
        [MemberNotNull(nameof(m_waitTimer), nameof(m_pauseScheduleTimer))]
        private void Init()
        {
            var settings = m_connection.ApplicationSettings;
            m_state = LiveControlState.Running;
            m_waitTimer = new System.Threading.Timer(m_waitTimer_Tick, this, System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);

            if (!string.IsNullOrEmpty(settings.StartupDelayDuration) && settings.StartupDelayDuration != "0")
            {
                var startupDelay = new TimeSpan(0);
                try { startupDelay = Library.Utility.Timeparser.ParseTimeSpan(settings.StartupDelayDuration); }
                catch (Exception ex) { Library.Logging.Log.WriteWarningMessage(LOGTAG, "ParseStartupDelayError", ex, "Failed to parse startup delay, continuing without it: {0}", settings.StartupDelayDuration); }

                if (startupDelay.Ticks > 0)
                {
                    m_waitTimeExpiration = DateTime.UtcNow.Add(startupDelay);
                    m_waitTimer.Change(ClampMilliseconds(startupDelay), System.Threading.Timeout.Infinite);
                    m_state = LiveControlState.Paused;
                }
            }

            var pausedUntil = settings.PausedUntil;
            if (pausedUntil != null)
            {
                if (pausedUntil.Value.Ticks == 0)
                {
                    m_waitTimeExpiration = new DateTime(0, DateTimeKind.Utc);
                    m_waitTimer.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
                    m_state = LiveControlState.Paused;
                }
                else if (pausedUntil.Value > DateTime.UtcNow && pausedUntil.Value > m_waitTimeExpiration)
                {
                    var period = pausedUntil.Value - DateTime.UtcNow;
                    if (period.TotalMilliseconds > 100)
                    {
                        m_waitTimeExpiration = pausedUntil.Value;
                        m_waitTimer.Change(ClampMilliseconds(period), System.Threading.Timeout.Infinite);
                        m_state = LiveControlState.Paused;
                    }
                }
            }

            UpdatePowerModeProvider();
            m_pauseScheduleTimer = new System.Threading.Timer(_ => { CheckPauseSchedule(); CheckMeteredConnection(); }, null, TimeSpan.FromSeconds(1), PauseScheduleInterval);
        }

        /// <summary>
        /// Reads a pause schedule, windows separated with semicolons, such as
        /// <c>Mon-Fri 08:00-18:00;Sat,Sun 10:00-12:00</c>
        /// </summary>
        /// <param name="text">The schedule, or null or empty for none</param>
        /// <returns>The windows</returns>
        /// <exception cref="FormatException">The text is not a schedule</exception>
        public static IReadOnlyList<TimeWindow> ParsePauseSchedule(string? text)
            => (text ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(TimeWindow.Parse)
                .ToList();

        /// <summary>
        /// Checks the pause schedule from the timer
        /// </summary>
        private void CheckPauseSchedule()
        {
            try
            {
                ApplyPauseSchedule(DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                Library.Logging.Log.WriteWarningMessage(LOGTAG, "PauseScheduleError", ex, "Failed to check the pause schedule: {0}", ex.Message);
            }
        }

        /// <summary>
        /// Pauses the server when a window of the pause schedule starts, until the window ends.
        /// A resume inside the window lasts until the next window starts, and a pause that lasts
        /// longer than the window is kept.
        /// </summary>
        /// <param name="utcNow">The time now</param>
        /// <returns>True if the server was paused</returns>
        public bool ApplyPauseSchedule(DateTime utcNow)
        {
            var settings = m_connection.ApplicationSettings;
            var text = settings.PauseSchedule;
            IReadOnlyList<TimeWindow> windows;
            try
            {
                windows = ParsePauseSchedule(text);
            }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException)
            {
                if (m_reportedPauseSchedule != text)
                {
                    m_reportedPauseSchedule = text;
                    Library.Logging.Log.WriteWarningMessage(LOGTAG, "InvalidPauseSchedule", ex, "The pause schedule \"{0}\" is not valid and is not used: {1}", text, ex.Message);
                }
                return false;
            }

            lock (m_lock)
            {
                // The window that started last is still on, whether or not the server was resumed in it
                if (m_pauseScheduleEnd != null && utcNow < m_pauseScheduleEnd.Value)
                    return false;
                m_pauseScheduleEnd = null;
                if (windows.Count == 0)
                    return false;

                var timezone = settings.Timezone;
                var localNow = DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), timezone), DateTimeKind.Unspecified);
                var localEnd = TimeWindow.EndOfWindows(windows, localNow);
                if (localEnd == null)
                    return false;

                // The end can fall in the hour that is skipped when the clocks go forward
                var end = localEnd.Value;
                if (timezone.IsInvalidTime(end))
                    end = end.AddHours(1);
                var endUtc = TimeZoneInfo.ConvertTimeToUtc(end, timezone);
                m_pauseScheduleEnd = endUtc;

                // A pause that lasts longer is kept; the times left are compared, as the time now is given
                if (m_state == LiveControlState.Paused && (m_pausedForSuspend || m_waitTimeExpiration.Ticks == 0 || m_waitTimeExpiration - DateTime.UtcNow >= endUtc - utcNow))
                    return false;

                Library.Logging.Log.WriteInformationMessage(LOGTAG, "PauseScheduleStarted", "Pausing until {0} by the pause schedule", end);
                Pause(endUtc - utcNow, m_state == LiveControlState.Paused && m_transfersPaused);
                return true;
            }
        }

        /// <summary>
        /// Checks the connection, and reports a failure instead of throwing it
        /// </summary>
        private void CheckMeteredConnection()
        {
            try
            {
                ApplyMeteredConnection();
            }
            catch (Exception ex)
            {
                Library.Logging.Log.WriteWarningMessage(LOGTAG, "MeteredConnectionCheckError", ex, "Failed to check whether the connection is metered: {0}", ex.Message);
            }
        }

        /// <summary>
        /// Pauses the server, transfers included, when the connection becomes metered and the
        /// "pause-on-metered-connection" setting is on, and resumes it when the connection is no
        /// longer metered or the setting is turned off.
        /// Only a pause made here is resumed here. A server that is already paused is left as it
        /// is, and is paused if that pause ends while the connection is still metered. A resume
        /// while the connection is metered lasts until the connection becomes metered again.
        /// </summary>
        /// <returns>True if the server was paused or resumed</returns>
        public bool ApplyMeteredConnection()
        {
            if (!m_connection.ApplicationSettings.PauseOnMeteredConnection)
            {
                lock (m_lock)
                {
                    m_meteredConnectionHandled = false;
                    if (!m_pausedForMeteredConnection)
                        return false;

                    Library.Logging.Log.WriteInformationMessage(LOGTAG, "MeteredConnectionPauseTurnedOff", "Resuming, as the server no longer pauses on a metered connection");
                    Resume();
                    return true;
                }
            }

            // Asked outside the lock, as the operating system can take a few seconds to answer
            var metered = m_isMeteredConnection();
            lock (m_lock)
            {
                // Not known: the server stays as it is
                if (metered == null)
                    return false;

                if (metered == false)
                {
                    m_meteredConnectionHandled = false;
                    if (!m_pausedForMeteredConnection)
                        return false;

                    Library.Logging.Log.WriteInformationMessage(LOGTAG, "MeteredConnectionEnded", "Resuming, as the connection is no longer metered");
                    Resume();
                    return true;
                }

                // Another pause is left to end on its own; the server is paused after it
                if (m_meteredConnectionHandled || m_state == LiveControlState.Paused)
                    return false;

                Library.Logging.Log.WriteInformationMessage(LOGTAG, "MeteredConnectionStarted", "Pausing, transfers included, as the connection is metered");
                m_transfersPaused = true;
                m_waitTimeExpiration = new DateTime(0, DateTimeKind.Utc);
                ResetTimer(null);
                m_pausedForMeteredConnection = true;
                m_meteredConnectionHandled = true;
                SetPauseMode();
                return true;
            }
        }

        /// <summary>
        /// Updates the current power mode provider, if changed
        /// </summary>
        public void UpdatePowerModeProvider()
        {
            try
            {
                var newProvider = m_connection.ApplicationSettings.PowerModeProvider;
                if (newProvider == m_currentPowerModeProvider)
                    return;

                if (m_powerModeProvider != null)
                    System.Threading.Interlocked.Exchange(ref m_powerModeProvider, null)?.Dispose();

                // Remember the setting before loading the provider, so a provider that cannot be
                // loaded is not tried, and reported, again until the setting changes
                m_currentPowerModeProvider = newProvider;
                m_powerModeProvider = PowerModeUtility.GetPowerModeProvider(newProvider);
                if (m_powerModeProvider != null)
                {
                    m_powerModeProvider.OnResume = OnResume;
                    m_powerModeProvider.OnSuspend = OnSuspend;
                }
            }
            catch (Exception ex)
            {
                Library.Logging.Log.WriteWarningMessage(LOGTAG, "PowerModeProviderError", ex, "Failed to set up the power mode provider, suspend and resume events will not be handled: {0}", ex.Message);
            }
        }

        /// <summary>
        /// Event that occurs when the timeout duration is exceeded
        /// </summary>
        /// <param name="sender">The sender of the event</param>
        private void m_waitTimer_Tick(object? sender)
        {
            lock (m_lock)
            {
                // The timer waits at most a day, so a longer pause sets it again
                var left = m_waitTimeExpiration - DateTime.UtcNow;
                if (m_state == LiveControlState.Paused && m_waitTimeExpiration.Ticks != 0 && left > TimeSpan.FromSeconds(1))
                    m_waitTimer.Change(ClampMilliseconds(left), System.Threading.Timeout.Infinite);
                else
                    Resume();
            }
        }

        /// <summary>
        /// Creates a new event object
        /// </summary>
        /// <param name="pausedForSuspend">If true, the pause is for the system being suspended</param>
        /// <returns>A new event object</returns>
        private LiveControlEvent CreateEvent(bool pausedForSuspend = false)
        {
            lock (m_lock)
                return new LiveControlEvent()
                {
                    State = m_state,
                    TransfersPaused = m_transfersPaused,
                    WaitTimeExpiration = m_waitTimeExpiration,
                    PausedForSuspend = pausedForSuspend,
                    PausedForMeteredConnection = m_pausedForMeteredConnection
                };
        }

        /// <summary>
        /// Internal helper to reset the timeout timer
        /// </summary>
        /// <param name="timeout">The time to wait</param>
        private void ResetTimer(string? timeout)
        {
            lock (m_lock)
                if (!string.IsNullOrEmpty(timeout))
                {
                    var delay = Library.Utility.Timeparser.ParseTimeSpan(timeout);
                    m_waitTimeExpiration = DateTime.UtcNow.Add(delay);
                    m_waitTimer.Change(ClampMilliseconds(delay), System.Threading.Timeout.Infinite);
                }
                else
                {
                    m_waitTimeExpiration = new DateTime(0, DateTimeKind.Utc);
                    m_waitTimer.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
                }
        }

        /// <summary>
        /// Internal helper to set the pause mode
        /// </summary>
        /// <param name="forSuspend">If true, the pause is for the system being suspended</param>
        private void SetPauseMode(bool forSuspend = false)
        {
            LiveControlEvent? ev = null;
            lock (m_lock)
            {
                if (m_state == LiveControlState.Running)
                {
                    m_state = LiveControlState.Paused;
                    if (StateChanged != null)
                        ev = CreateEvent(forSuspend);
                }

                // The event is sent under the lock, so that events reach the handler in the order
                // the state changed. The handler pauses or resumes the queue by the state in the
                // event, so a pause and a resume from two threads that were handled the other way
                // round would leave the queue paused while the state is running.
                if (ev != null)
                    StateChanged?.Invoke(ev);
            }
        }

        /// <summary>
        /// Pauses the backups until resumed
        /// </summary>
        public void Pause(bool alsoTransfers)
        {
            LiveControlEvent? ev = null;
            lock (m_lock)
            {
                // A pause or resume from elsewhere takes over a pause for a metered connection
                m_pausedForMeteredConnection = false;
                m_transfersPaused = alsoTransfers;
                m_waitTimeExpiration = new DateTime(0, DateTimeKind.Utc);

                ResetTimer(null);

                if (m_state == LiveControlState.Paused)
                    ev = StateChanged == null ? null : CreateEvent();
                else
                    SetPauseMode();

                // Sent under the lock, as in SetPauseMode
                if (ev != null)
                    StateChanged?.Invoke(ev);
            }
        }

        /// <summary>
        /// Resumes a backups to the running state
        /// </summary>
        public void Resume()
        {
            LiveControlEvent? ev = null;
            lock (m_lock)
            {
                // A pause or resume from elsewhere takes over a pause for a metered connection
                m_pausedForMeteredConnection = false;
                if (m_state == LiveControlState.Paused)
                {
                    //Make sure that the timer is cleared
                    ResetTimer(null);

                    m_transfersPaused = false;
                    m_waitTimeExpiration = new DateTime(0, DateTimeKind.Utc);
                    m_state = LiveControlState.Running;
                    if (StateChanged != null)
                        ev = CreateEvent();
                }

                // Sent under the lock, as in SetPauseMode
                if (ev != null)
                    StateChanged?.Invoke(ev);
            }
        }

        /// <summary>
        /// Suspends the backups for a given period
        /// </summary>
        /// <param name="timeout">The duration to wait</param>
        /// <param name="alsoTransfers">If true, also pause the transfers</param>
        public void Pause(string timeout, bool alsoTransfers)
        {
            Pause(Duplicati.Library.Utility.Timeparser.ParseTimeSpan(timeout), alsoTransfers);
        }

        /// <summary>
        /// Suspends the backups for a given period
        /// </summary>
        /// <param name="timeout">The duration to wait</param>
        /// <param name="alsoTransfers">If true, also pause the transfers</param>
        public void Pause(TimeSpan timeout, bool alsoTransfers)
        {
            LiveControlEvent? ev = null;
            lock (m_lock)
            {
                // A pause or resume from elsewhere takes over a pause for a metered connection
                m_pausedForMeteredConnection = false;
                m_waitTimeExpiration = DateTime.UtcNow.Add(timeout);
                m_waitTimer.Change(ClampMilliseconds(timeout), System.Threading.Timeout.Infinite);
                m_transfersPaused = alsoTransfers;


                //We change the time, so we issue a new event
                if (m_state == LiveControlState.Paused)
                    ev = StateChanged == null ? null : CreateEvent();
                else
                    SetPauseMode();

                // Sent under the lock, as in SetPauseMode
                if (ev != null)
                    StateChanged?.Invoke(ev);
            }
        }

        /// <summary>
        /// Gets the time the current pause is expected to end
        /// </summary>
        public DateTime EstimatedPauseEnd { get { return m_waitTimeExpiration; } }

        /// <summary>
        /// Method called when the power mode provider signals suspend
        /// </summary>
        private void OnSuspend()
        {
            lock (m_powerEventLock)
            {
                //If we are running, register as being paused due to suspending
                if (this.m_state == LiveControlState.Running)
                {
                    this.SetPauseMode(forSuspend: true);
                    m_pausedForSuspend = true;
                    m_suspendMinimumPause = new DateTime(0, DateTimeKind.Utc);
                }
                else
                {
                    if (m_waitTimeExpiration.Ticks != 0)
                    {
                        m_pausedForSuspend = true;
                        m_suspendMinimumPause = this.EstimatedPauseEnd;
                        ResetTimer(null);
                    }
                }
            }
        }

        /// <summary>
        /// Method called when the power mode provider signals resume
        /// </summary>
        private void OnResume()
        {
            lock (m_powerEventLock)
            {
                //If we have been been paused due to suspending, we un-pause now
                if (m_pausedForSuspend)
                {
                    long delayTicks = (m_suspendMinimumPause - DateTime.UtcNow).Ticks;

                    var appset = m_connection.ApplicationSettings;
                    if (!string.IsNullOrEmpty(appset.StartupDelayDuration) && appset.StartupDelayDuration != "0")
                        try { delayTicks = Math.Max(delayTicks, Library.Utility.Timeparser.ParseTimeSpan(appset.StartupDelayDuration).Ticks); }
                        catch (Exception ex) { Library.Logging.Log.WriteWarningMessage(LOGTAG, "ParseStartupDelayError", ex, "Failed to parse startup delay, continuing without it: {0}", appset.StartupDelayDuration); }

                    if (delayTicks > 0)
                    {
                        this.Pause(TimeSpan.FromTicks(delayTicks), true);
                    }
                    else
                    {
                        this.Resume();
                    }
                }

                m_pausedForSuspend = false;
                m_suspendMinimumPause = new DateTime(0, DateTimeKind.Utc);
            }
        }

    }
}
