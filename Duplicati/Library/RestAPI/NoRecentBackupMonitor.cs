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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoCoL;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Modules.Builtin;
using Duplicati.Library.Utility;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;

namespace Duplicati.Server
{
    /// <summary>
    /// Tells the user when a backup has not completed for the time set with --notify-when-no-backup-for.
    /// It only looks at the time of the last completed run, so it does not matter why there was none.
    /// It does not use the scheduler or the task queue to run, as either can be what stopped the backups.
    /// </summary>
    public sealed class NoRecentBackupMonitor
    {
        private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType<NoRecentBackupMonitor>();

        /// <summary>
        /// The server-only option that sets the time without a completed run after which the user is told
        /// </summary>
        public const string NOTIFY_WHEN_NO_BACKUP_OPTION = "notify-when-no-backup-for";

        /// <summary>
        /// The message ID of the notification, and the help ID of the error in the reports
        /// </summary>
        public const string NO_RECENT_BACKUP_MESSAGE_ID = "NoRecentBackup";

        /// <summary>
        /// How often the backups are checked
        /// </summary>
        internal static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);

        /// <summary>
        /// The time the computer must have been awake before the user is told, so the
        /// backups that were missed while it was off or asleep get the time to run
        /// </summary>
        internal static readonly TimeSpan StartupGrace = TimeSpan.FromHours(1);

        /// <summary>
        /// Sends a report about a backup
        /// </summary>
        /// <param name="backup">The backup</param>
        /// <param name="options">The options of the backup</param>
        /// <param name="url">The destination of the backup</param>
        /// <param name="error">What to report</param>
        internal delegate Task ReportSender(IBackup backup, Dictionary<string, string?> options, string url, Exception error);

        private readonly Connection m_connection;
        private readonly IQueueRunnerService m_queueRunnerService;
        private readonly ReportSender m_sendReport;

        /// <summary>
        /// The time the user was last told about each backup
        /// </summary>
        private readonly Dictionary<string, DateTime> m_lastNotice = [];

        /// <summary>
        /// The option values that a warning was logged for
        /// </summary>
        private readonly HashSet<(string BackupId, string Value)> m_warnedValues = [];

        /// <summary>
        /// The time each backup without a completed run was first seen
        /// </summary>
        private readonly Dictionary<string, DateTime> m_firstSeen = [];

        /// <summary>
        /// The time of the previous check
        /// </summary>
        private DateTime m_lastCheck;

        /// <summary>
        /// The time since which the checks have been made without a gap
        /// </summary>
        private DateTime m_awakeSince;

        /// <summary>
        /// Creates the monitor, without starting it
        /// </summary>
        /// <param name="connection">The server database connection</param>
        /// <param name="queueRunnerService">The task queue</param>
        /// <param name="applicationSettings">The application settings</param>
        public NoRecentBackupMonitor(Connection connection, IQueueRunnerService queueRunnerService, IApplicationSettings applicationSettings)
            : this(connection, queueRunnerService, DateTime.UtcNow,
                (backup, options, url, error) => SendReportsAsync(backup, options, url, error, applicationSettings.SecretProvider))
        {
        }

        /// <summary>
        /// Creates the monitor with another start time and way to send reports
        /// </summary>
        internal NoRecentBackupMonitor(Connection connection, IQueueRunnerService queueRunnerService, DateTime now, ReportSender sendReport)
        {
            m_connection = connection;
            m_queueRunnerService = queueRunnerService;
            m_sendReport = sendReport;
            m_lastCheck = m_awakeSince = now;
        }

        /// <summary>
        /// Starts checking the backups
        /// </summary>
        /// <param name="stopToken">Stops the checks</param>
        public void Start(CancellationToken stopToken)
            => Task.Run(async () =>
            {
                while (!stopToken.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(CheckInterval, stopToken).ConfigureAwait(false);
                        await CheckAsync(DateTime.UtcNow).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stopToken.IsCancellationRequested)
                    {
                    }
                    catch (Exception ex)
                    {
                        Library.Logging.Log.WriteWarningMessage(LOGTAG, "NoRecentBackupCheckFailed", ex, "Failed to check when the backups last completed");
                    }
                }
            }).FireAndForget();

        /// <summary>
        /// Checks all backups, and tells the user about those without a recent run
        /// </summary>
        /// <param name="now">The current time, in UTC</param>
        internal async Task CheckAsync(DateTime now)
        {
            // The checks stop while the computer sleeps, so a gap shows that it did
            if (now < m_lastCheck || now - m_lastCheck > CheckInterval * 2)
                m_awakeSince = now;
            m_lastCheck = now;

            // Backups from the database always have an ID
            foreach (var id in m_connection.Backups.Select(x => x.ID!))
            {
                // A failure for one backup must not hide the others
                try
                {
                    if (m_connection.GetBackup(id) is { Enabled: true } backup)
                        await CheckBackupAsync(backup, id, now).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Library.Logging.Log.WriteWarningMessage(LOGTAG, "NoRecentBackupCheckFailed", ex, "Failed to check when backup {0} last completed", id);
                }
            }
        }

        /// <summary>
        /// Checks a backup
        /// </summary>
        private async Task CheckBackupAsync(IBackup backup, string id, DateTime now)
        {
            var options = Runner.GetCommonOptions(m_connection);
            Runner.ApplyOptions(m_connection, backup, options, false, out var url);
            if (GetLimit(backup, id, options) is not { } limit)
                return;

            var lastRun = GetLastCompletedRun(backup);
            if (lastRun == null)
                m_firstSeen.TryAdd(id, now);
            else
                m_firstSeen.Remove(id);

            if (now - (lastRun ?? m_firstSeen[id]) < limit)
                return;

            // After the computer was off, the backup gets the time to run before anything is said
            if (now - m_awakeSince < (limit < StartupGrace ? limit : StartupGrace) || IsAboutToComplete(id, limit, now))
                return;

            // The user is told again each time the limit has passed. After a restart, the time comes from
            // the notification, which stays until a run completes or the user dismisses it.
            DateTime? lastNotice = m_lastNotice.TryGetValue(id, out var sent)
                ? sent
                : m_connection.GetNotifications()
                    .FirstOrDefault(x => x.BackupID == id && x.MessageID == NO_RECENT_BACKUP_MESSAGE_ID)?.Timestamp.ToUniversalTime();
            if (lastNotice > lastRun.GetValueOrDefault() && now - lastNotice < limit)
                return;

            m_lastNotice[id] = now;

            var message = lastRun == null
                ? Strings.NoRecentBackupMonitor.NeverCompleted(backup.Name)
                : Strings.NoRecentBackupMonitor.NotCompletedSince(backup.Name, TimeZoneInfo.ConvertTimeFromUtc(lastRun.Value, m_connection.ApplicationSettings.Timezone).ToString("g"));
            Library.Logging.Log.WriteWarningMessage(LOGTAG, NO_RECENT_BACKUP_MESSAGE_ID, null, "{0}", message);

            m_connection.RegisterNotification(
                NotificationType.Warning,
                Strings.NoRecentBackupMonitor.Title(backup.Name),
                message,
                null,
                id,
                "backup:show-log",
                null,
                NO_RECENT_BACKUP_MESSAGE_ID,
                LOGTAG,
                (n, all) => all.FirstOrDefault(x => x.BackupID == n.BackupID && x.MessageID == n.MessageID) ?? n);

            await m_sendReport(backup, options, url, new UserInformationException(message, NO_RECENT_BACKUP_MESSAGE_ID)).ConfigureAwait(false);
        }

        /// <summary>
        /// Reads the time without a completed run after which the user is told
        /// </summary>
        /// <returns>The time, or null if the user is not told</returns>
        private TimeSpan? GetLimit(IBackup backup, string id, Dictionary<string, string?> options)
        {
            var value = options.GetValueOrDefault(NOTIFY_WHEN_NO_BACKUP_OPTION);
            if (string.IsNullOrWhiteSpace(value))
                return null;

            try
            {
                var limit = Timeparser.ParseTimeSpan(value);
                return limit > TimeSpan.Zero ? limit : null;
            }
            catch
            {
                // The value is not logged, as option values can hold secrets
                if (m_warnedValues.Add((id, value)))
                    Library.Logging.Log.WriteWarningMessage(LOGTAG, "InvalidNotifyWhenNoBackup", null,
                        "Ignoring the {0} option for backup {1} because its value is not a valid timespan.", NOTIFY_WHEN_NO_BACKUP_OPTION, backup.Name);
                return null;
            }
        }

        /// <summary>
        /// Gets the time the last completed run of a backup finished
        /// </summary>
        private static DateTime? GetLastCompletedRun(IBackup backup)
            => backup.Metadata != null && backup.Metadata.TryGetValue(LastRunMetadata.FinishedKey(backup.OperationType), out var value)
                && Library.Utility.Utility.TryDeserializeDateTime(value, out var finished)
                    ? finished.ToUniversalTime()
                    : null;

        /// <summary>
        /// Checks if the backup is running, or waits in a queue that is moving. A run that takes
        /// longer than the limit counts as stuck, and so does a queue where nothing is running.
        /// </summary>
        private bool IsAboutToComplete(string backupId, TimeSpan limit, DateTime now)
        {
            var active = m_queueRunnerService.GetActiveTasks();
            return active.Any(x => now - (x.TaskStarted?.ToUniversalTime() ?? now) < limit)
                && active.Concat(m_queueRunnerService.GetCurrentTasks()).Any(x => x.BackupID == backupId);
        }

        /// <summary>
        /// Sends a report with the message modules that are set up for the backup, such as email.
        /// The modules decide if it is sent, as they do for a run that failed.
        /// </summary>
        /// <param name="backup">The backup</param>
        /// <param name="options">The options of the backup</param>
        /// <param name="url">The destination of the backup</param>
        /// <param name="error">What to report</param>
        /// <param name="secretProvider">The secret provider of the server, if any</param>
        internal static async Task SendReportsAsync(IBackup backup, Dictionary<string, string?> options, string url, Exception error, ISecretProvider? secretProvider)
        {
            Scheduler.RemoveSchedulerOptions(options);
            await SecretProviderHelper.ApplySecretProviderAsync([], [], options, secretProvider, CancellationToken.None).ConfigureAwait(false);

            var parsed = new Options(options);
            var operation = (backup.OperationType == OperationType.Sync ? OperationMode.Sync : OperationMode.Backup).ToString();

            // Only the modules that send messages are used. A script or a metric would take it for a run that failed.
            foreach (var key in Library.DynamicLoader.GenericLoader.Modules.OfType<ReportHelper>()
                .Where(x => !parsed.DisableModules.Contains(x.Key, StringComparer.OrdinalIgnoreCase)
                    && (x.LoadAsDefault || parsed.EnableModules.Contains(x.Key, StringComparer.OrdinalIgnoreCase)))
                .Select(x => x.Key))
            {
                var module = Library.DynamicLoader.GenericLoader.GetModule(key) as ReportHelper;
                try
                {
                    if (module == null)
                        continue;

                    var remoteUrl = url;
                    var sources = backup.Sources;
                    module.Configure(options);
                    module.OnStart(operation, ref remoteUrl, ref sources);
                    module.OnFinish(null, error);
                }
                catch (Exception ex)
                {
                    Library.Logging.Log.WriteWarningMessage(LOGTAG, "NoRecentBackupReportFailed", ex, "Failed to send a report with {0}", key);
                }
                finally
                {
                    (module as IDisposable)?.Dispose();
                }
            }
        }
    }
}
