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
using System.Linq;
using System.Threading;
using Duplicati.Library.AutoUpdater;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;

namespace Duplicati.Server
{
    /// <summary>
    /// The thread that checks on the update server if new versions are available
    /// </summary>
    public class UpdatePollThread(Connection connection, EventPollNotify eventPollNotify)
    {
        private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType<UpdatePollThread>();

        /// <summary>
        /// Raised on the poll thread when an update check finds a version newer than the running one
        /// </summary>
        public event Action<UpdateInfo>? UpdateFound;

        private Thread? m_thread;
        private volatile bool m_terminated = false;
        private volatile bool m_forceCheck = false;
        private readonly object m_lock = new object();
        private readonly AutoResetEvent m_waitSignal = new AutoResetEvent(false);
        private double m_downloadProgress;
        private bool m_disableChecks = false;
        private volatile bool m_installInProgress = false;

        public bool IsUpdateRequested { get; private set; } = false;

        /// <summary>
        /// True while an install is driven from outside the poll thread; checks are suspended and the state is not reset
        /// </summary>
        public bool InstallInProgress => m_installInProgress;

        public UpdatePollerStates ThreadState { get; private set; }

        /// <summary>
        /// Why the last update check could not be done, or null if it was done or none has run yet.
        /// Set before the state returns to waiting, and cleared when a new check starts.
        /// </summary>
        public string? LastCheckError { get; private set; }

        /// <summary>
        /// When the last update check finished, in UTC, or null if none has finished yet.
        /// Set together with <see cref="LastCheckError"/>, so a client can tell that a check finished
        /// even when it did not see the checking state.
        /// </summary>
        public DateTime? LastCheckFinished { get; private set; }

        /// <summary>
        /// Checks the update server; replaced by tests
        /// </summary>
        internal Func<ReleaseType, (UpdateInfo? Update, Exception? Error)> CheckForUpdate { get; set; }
            = channel => (UpdaterManager.CheckForUpdate(channel, out var error), error);
        public double DownloadProgess
        {
            get { return m_downloadProgress; }

            private set
            {
                var oldv = m_downloadProgress;
                m_downloadProgress = value;
                if ((int)(oldv * 100) != (int)(value * 100))
                    eventPollNotify.SignalNewEvent();
            }
        }

        public void Init(bool disableChecks)
        {
            m_disableChecks = disableChecks;
            ThreadState = UpdatePollerStates.Waiting;
            m_thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "UpdatePollThread"
            };
            m_thread.Start();
        }

        public void CheckNow()
        {
            lock (m_lock)
            {
                if (m_installInProgress)
                    return;
                m_forceCheck = true;
                m_waitSignal.Set();
            }
        }

        /// <summary>
        /// Suspends update checks while an install is driven from outside the poll thread
        /// </summary>
        public void BeginExternalInstall()
        {
            lock (m_lock)
            {
                m_installInProgress = true;
                m_forceCheck = false;
            }
        }

        /// <summary>
        /// Reports the state of an external install
        /// </summary>
        /// <param name="state">The state to show</param>
        /// <param name="progress">The progress, 0 to 1</param>
        public void SetExternalInstallState(UpdatePollerStates state, double progress)
        {
            ThreadState = state;
            m_downloadProgress = progress;
            eventPollNotify.SignalNewEvent();
        }

        /// <summary>
        /// Resumes update checks after an external install ended without the server exiting
        /// </summary>
        public void EndExternalInstall()
        {
            lock (m_lock)
            {
                m_installInProgress = false;
                ThreadState = UpdatePollerStates.Waiting;
                m_downloadProgress = 0;
                m_waitSignal.Set();
            }
            eventPollNotify.SignalNewEvent();
        }

        public void Terminate()
        {
            lock (m_lock)
            {
                m_terminated = true;
                m_waitSignal.Set();
            }
        }

        public void Reschedule()
        {
            m_waitSignal.Set();
        }

        private void Run()
        {
            // Wait on startup
            m_waitSignal.WaitOne(TimeSpan.FromMinutes(1), true);

            while (!m_terminated)
            {
                if (m_installInProgress)
                {
                    m_waitSignal.WaitOne(TimeSpan.FromSeconds(5), true);
                    continue;
                }

                var nextCheck = connection.ApplicationSettings.NextUpdateCheck;

                var maxcheck = TimeSpan.FromDays(7);
                try
                {
                    maxcheck = Library.Utility.Timeparser.ParseTimeSpan(connection.ApplicationSettings.UpdateCheckInterval);
                }
                catch
                {
                    Database.ServerSettings.ReportUnusableUpdateCheckInterval(connection.ApplicationSettings.UpdateCheckInterval);
                }

                // If we have some weirdness, just check now
                if (nextCheck - DateTime.UtcNow > maxcheck)
                    nextCheck = DateTime.UtcNow - TimeSpan.FromSeconds(1);

                if (nextCheck < DateTime.UtcNow || m_forceCheck)
                {
                    DateTime started = DateTime.UtcNow;
                    connection.ApplicationSettings.LastUpdateCheck = started;
                    nextCheck = connection.ApplicationSettings.NextUpdateCheck;

                    // If this is not forced, and we have disabled checks, we just update the next check time
                    if (m_disableChecks && !m_forceCheck)
                        continue;

                    lock (m_lock)
                        m_forceCheck = false;

                    LastCheckError = null;
                    ThreadState = UpdatePollerStates.Checking;
                    eventPollNotify.SignalNewEvent();

                    if (!Enum.TryParse<ReleaseType>(connection.ApplicationSettings.UpdateChannel, true, out var rt))
                        rt = ReleaseType.Unknown;

                    // Choose the default channel in case we have unknown
                    rt = rt == ReleaseType.Unknown ? AutoUpdateSettings.DefaultUpdateChannel : rt;

                    try
                    {
                        var (update, error) = CheckForUpdate(rt);
                        if (update != null)
                            connection.ApplicationSettings.UpdatedVersion = update;
                        else if (error != null)
                            LastCheckError = error.Message;
                    }
                    catch (Exception ex)
                    {
                        LastCheckError = ex.Message;
                    }

                    // It could be that we have registered an update from a more unstable channel, 
                    // but the user has switched to a more stable channel.
                    // In that case we discard the old update to avoid offering it.
                    if (connection.ApplicationSettings.UpdatedVersion != null)
                    {
                        Library.AutoUpdater.ReleaseType updatert;
                        var updatertstring = connection.ApplicationSettings.UpdatedVersion.ReleaseType;
                        if (string.Equals(updatertstring, "preview", StringComparison.OrdinalIgnoreCase))
                            updatertstring = Library.AutoUpdater.ReleaseType.Experimental.ToString();

                        if (!Enum.TryParse<Library.AutoUpdater.ReleaseType>(updatertstring, true, out updatert))
                            updatert = Duplicati.Library.AutoUpdater.ReleaseType.Nightly;

                        if (updatert == Duplicati.Library.AutoUpdater.ReleaseType.Unknown)
                            updatert = Duplicati.Library.AutoUpdater.ReleaseType.Nightly;

                        if (updatert > rt)
                            connection.ApplicationSettings.UpdatedVersion = null;
                    }

                    // If the update is the same or older than the current version, we discard it
                    // NOTE: This check is also inside the UpdaterManager.CheckForUpdate method,
                    // but we may have a stale version recorded, so we force-clear it here
                    if (connection.ApplicationSettings.UpdatedVersion != null)
                    {
                        if (UpdaterManager.TryParseVersion(connection.ApplicationSettings.UpdatedVersion.Version) <= UpdaterManager.TryParseVersion(UpdaterManager.SelfVersion.Version))
                            connection.ApplicationSettings.UpdatedVersion = null;
                    }

                    var updatedinfo = connection.ApplicationSettings.UpdatedVersion;
                    if (updatedinfo != null && UpdaterManager.TryParseVersion(updatedinfo.Version) > UpdaterManager.TryParseVersion(UpdaterManager.SelfVersion.Version))
                    {
                        var package = updatedinfo.FindPackage();

                        connection.RegisterNotification(
                                    NotificationType.Information,
                                    "Found update",
                                    updatedinfo.Displayname ?? "",
                                    null,
                                    null,
                                    "update:new",
                                    null,
                                    "NewUpdateFound",
                                    null,
                                    (self, all) =>
                                    {
                                        return all.FirstOrDefault(x => x.Action == "update:new") ?? self;
                                    }
                                );

                        try
                        {
                            UpdateFound?.Invoke(updatedinfo);
                        }
                        catch (Exception ex)
                        {
                            Library.Logging.Log.WriteWarningMessage(LOGTAG, "UpdateFoundHandlerFailed", ex, "Failed to handle the update {0}: {1}", updatedinfo.Displayname, ex.Message);
                        }
                    }

                    LastCheckFinished = DateTime.UtcNow;
                }

                if (!m_installInProgress)
                {
                    DownloadProgess = 0;

                    if (ThreadState != UpdatePollerStates.Waiting)
                    {
                        ThreadState = UpdatePollerStates.Waiting;
                        eventPollNotify.SignalNewEvent();
                    }
                }

                var waitTime = nextCheck - DateTime.UtcNow;

                // Guard against spin-loop
                if (waitTime.TotalSeconds < 5)
                    waitTime = TimeSpan.FromSeconds(5);

                // Guard against year-long waits
                // A re-check does not cause an update check
                if (waitTime.TotalDays > 1)
                    waitTime = TimeSpan.FromDays(1);

                m_waitSignal.WaitOne(waitTime, true);
            }
        }
    }
}

