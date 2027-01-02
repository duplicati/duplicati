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
using System.IO;
using System.Linq;
using Duplicati.Server.Serialization.Interface;
using System.Text;
using Duplicati.Library.RestAPI;
using Duplicati.Library.Encryption;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Main;
using Duplicati.Library.AutoUpdater;
using System.Data;
using Duplicati.Library.Main.Database;
using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using System.Text.RegularExpressions;
using Duplicati.WebserverCore.Abstractions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Duplicati.Library.Common.IO;


namespace Duplicati.Server.Database
{
    public class Connection : IDisposable
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType<Connection>();

        /// <summary>
        /// The placeholder for passwords in the UI
        /// </summary>
        public const string PASSWORD_PLACEHOLDER = "***************";

        private readonly IDbConnection m_connection;
        private readonly IDbCommand m_errorcmd;
        public readonly object m_lock = new object();
        public const int ANY_BACKUP_ID = -1;
        public const int SERVER_SETTINGS_ID = -2;
        private readonly Dictionary<string, (Backup Backup, Schedule? Schedule)> m_temporaryBackups = new();
        private readonly bool m_encryptSensitiveFields;
        private readonly EncryptedFieldHelper.KeyInstance? m_key;
        private IServiceProvider? m_serviceProvider;
        private INotificationUpdateService? m_notificationUpdateService;
        private EventPollNotify? m_eventPollNotifyer;
        private readonly string m_dataFolder;

        private static readonly HashSet<string> _encryptedFields =
            BackendLoader.Backends.SelectMany(x => x.SupportedCommands ?? [])
                .Concat(EncryptionLoader.Modules.SelectMany(x => x.SupportedCommands ?? []))
                .Concat(CompressionLoader.Modules.SelectMany(x => x.SupportedCommands ?? []))
                .Concat(GenericLoader.Modules.SelectMany(x => x.SupportedCommands ?? []))
                .Concat(WebLoader.Modules.SelectMany(x => x.SupportedCommands ?? []))
                .Concat(SourceProviderLoader.Modules.SelectMany(x => x.SupportedCommands ?? []))
                .Concat(RestoreDestinationProviderLoader.Modules.SelectMany(x => x.SupportedCommands ?? []))
                .Concat(new Options(new Dictionary<string, string?>()).SupportedCommands)
                .Where(x => x.Type == Library.Interface.CommandLineArgument.ArgumentType.Password)
                .SelectMany(x => new string[] { x.Name }.Concat(x.Aliases ?? []))
                .SelectMany(x => new string[] { x, $"--{x}" })
                .Concat([
                    ServerSettings.CONST.JWT_CONFIG,
                    ServerSettings.CONST.PBKDF_CONFIG,
                    ServerSettings.CONST.REMOTE_CONTROL_CONFIG,
                    ServerSettings.CONST.SERVER_SSL_CERTIFICATE,
                    ServerSettings.CONST.SERVER_SSL_CERTIFICATEPASSWORD,
                    ServerSettings.CONST.SERVER_CA_CERTIFICATE_KEY,
                    ServerSettings.CONST.SERVER_CA_CERTIFICATE_PASSWORD,
                    ServerSettings.CONST.REMOTE_CONTROL_STORAGE_API_KEY,
                    ServerSettings.CONST.CLIENT_LICENSE_KEY
                ])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        public static IReadOnlySet<string> PasswordFieldNames => _encryptedFields;

        private static readonly HashSet<string> _backendPasswordFields =
            BackendLoader.Backends.SelectMany(x => x.SupportedCommands ?? [])
                .Where(x => x.Type == Library.Interface.CommandLineArgument.ArgumentType.Password)
                .SelectMany(x => new string[] { x.Name }.Concat(x.Aliases ?? []))
                .SelectMany(x => new string[] { x, $"--{x}" })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The names of the options that hold a secret which a backend sends to its server,
        /// with and without the leading dashes. They are a part of <see cref="PasswordFieldNames"/>.
        /// </summary>
        public static IReadOnlySet<string> BackendPasswordFieldNames => _backendPasswordFields;

        private Action? m_startOrStopUsageReporter;

        public Connection(IDbConnection connection, bool disableFieldEncryption, EncryptedFieldHelper.KeyInstance? key, string dataFolder, Action? startOrStopUsageReporter)
        {
            m_dataFolder = dataFolder;
            m_encryptSensitiveFields = !disableFieldEncryption;
            m_key = key;
            if (m_encryptSensitiveFields && m_key == null)
                throw new ArgumentNullException(nameof(key), "Key must be provided if encryption is enabled");

            m_connection = connection;
            m_errorcmd = m_connection.CreateCommand(@"INSERT INTO ""ErrorLog"" (""BackupID"", ""Message"", ""Exception"", ""Timestamp"") VALUES (@BackupId,@Message,@Exception,@Timestamp)");
            m_startOrStopUsageReporter = startOrStopUsageReporter;

            this.ApplicationSettings = new ServerSettings(this);
        }

        public void UpdateUsageReporterCallback(Action startOrStopUsageReporter)
            => m_startOrStopUsageReporter = startOrStopUsageReporter;

        /// <summary>
        /// The service provider is used to resolve dependencies
        /// </summary>
        internal IServiceProvider? ServiceProvider => m_serviceProvider;

        /// <summary>
        /// Raised with the id of a backup after it was saved or deleted, once the change is
        /// committed. Handlers run on the caller's thread, which may hold the connection lock,
        /// so they must return quickly.
        /// </summary>
        public event Action<string>? BackupChanged;

        /// <summary>
        /// Raises <see cref="BackupChanged"/>; a failing handler does not fail the change
        /// </summary>
        /// <param name="backupId">The backup id</param>
        private void OnBackupChanged(string? backupId)
        {
            if (string.IsNullOrWhiteSpace(backupId))
                return;

            try
            {
                BackupChanged?.Invoke(backupId);
            }
            catch (Exception ex)
            {
                Library.Logging.Log.WriteWarningMessage(LOGTAG, "BackupChangedHandlerFailed", ex, "A handler failed for the change of backup {0}", backupId);
            }
        }

        /// <summary>
        /// Set the service provider to be used for resolving dependencies
        /// </summary>
        /// <param name="sp">The service provider</param>
        public void SetServiceProvider(IServiceProvider sp)
        {
            m_serviceProvider = sp;
            m_notificationUpdateService = sp?.GetRequiredService<INotificationUpdateService>();
            m_eventPollNotifyer = sp?.GetRequiredService<EventPollNotify>();
        }

        public bool IsEncryptingFields => m_encryptSensitiveFields;

        public void ReWriteAllFieldsIfEncryptionChanged()
        {
            // The token is automatically decrypted when the settings are loaded
            // In case the password has changed, this will fail and return the encrypted
            // hex-string, but will crash before reaching this point
            var changed = this.ApplicationSettings.EncryptedFields != m_encryptSensitiveFields;
            if (changed)
            {
                var backups = this.Backups;
                foreach (var b in backups)
                {
                    ((Backup)b).LoadChildren(this);
                    AddOrUpdateBackup(b, false, null);
                }

                this.SetSettings(this.GetSettings(ANY_BACKUP_ID), ANY_BACKUP_ID);
                this.ApplicationSettings.EncryptedFields = m_encryptSensitiveFields;
            }

            // Earlier versions changed the setting without the connection strings, so they are checked on each start
            changed |= ReWriteConnectionStringUrls();
            // Earlier versions stored the options of the additional destinations as text, also with encryption
            changed |= ReWriteBackupTargetUrlOptions();

            if (changed)
            {
                // Also vacuum the database to reclaim space and flush any unencrypted data.
                // SQLite refuses to VACUUM while any other statement is running on the
                // connection, so this must hold the lock like every other access.
                lock (m_lock)
                    using (var cmd = this.m_connection.CreateCommand("VACUUM"))
                        cmd.ExecuteNonQuery();
            }
        }

        /// <summary>
        /// Stores the URLs of the connection strings again that are encrypted when they should not be, or the reverse
        /// </summary>
        /// <returns><c>true</c> if any were changed; <c>false</c> otherwise</returns>
        private bool ReWriteConnectionStringUrls()
        {
            lock (m_lock)
            {
                var changed = false;
                var stored = ReadFromDb(
                    rd => (ID: ConvertToInt64(rd, 0), BaseUrl: ConvertToString(rd, 1) ?? ""),
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"", ""BaseUrl"" FROM ""ConnectionString"""))
                    .Where(x => EncryptedFieldHelper.IsEncryptedString(x.BaseUrl) != m_encryptSensitiveFields);

                using var cmd = m_connection.CreateCommand(@"UPDATE ""ConnectionString"" SET ""BaseUrl"" = @BaseUrl WHERE ""ID"" = @ID");
                foreach (var (id, storedUrl) in stored)
                {
                    string url;
                    try
                    {
                        url = m_encryptSensitiveFields ? EncryptedFieldHelper.Encrypt(storedUrl, m_key) : EncryptedFieldHelper.Decrypt(storedUrl, m_key);
                    }
                    catch (Exception ex)
                    {
                        // It can be encrypted with a key that is no longer used, which must not keep the server from starting
                        Library.Logging.Log.WriteWarningMessage(LOGTAG, "ConnectionStringNotReadable", ex, "The connection string with ID {0} could not be decrypted and is left as it is", id);
                        continue;
                    }

                    cmd.SetParameterValue("@BaseUrl", url)
                        .SetParameterValue("@ID", id)
                        .ExecuteNonQuery();
                    changed = true;
                }

                return changed;
            }
        }

        /// <summary>
        /// Stores the options of the additional destinations again that are encrypted when they should not be, or the reverse
        /// </summary>
        /// <returns><c>true</c> if any were changed; <c>false</c> otherwise</returns>
        private bool ReWriteBackupTargetUrlOptions()
        {
            lock (m_lock)
            {
                var changed = false;
                var stored = ReadFromDb(
                    rd => (ID: ConvertToInt64(rd, 0), Options: ConvertToString(rd, 1) ?? ""),
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"", ""Options"" FROM ""BackupTargetUrl"" WHERE ""Options"" IS NOT NULL AND ""Options"" != ''"));

                using var cmd = m_connection.CreateCommand(@"UPDATE ""BackupTargetUrl"" SET ""Options"" = @Options WHERE ""ID"" = @ID");
                foreach (var (id, storedOptions) in stored)
                {
                    var rewritten = false;
                    string options;
                    try
                    {
                        // An earlier version can have saved values as text next to encrypted ones, so each value is checked
                        options = MapTargetOptionValues(storedOptions, value =>
                        {
                            if (IsEncryptedTargetOptionValue(value, out _) == m_encryptSensitiveFields)
                                return value;

                            rewritten = true;
                            return m_encryptSensitiveFields ? EncryptTargetOptionValue(value, m_key) : DecryptTargetOptionValue(value, m_key);
                        });
                    }
                    catch (Exception ex)
                    {
                        // They can be encrypted with a key that is no longer used, which must not keep the server from starting
                        Library.Logging.Log.WriteWarningMessage(LOGTAG, "TargetOptionsNotReadable", ex, "The options of the additional destination with ID {0} could not be stored again and are left as they are", id);
                        continue;
                    }

                    if (!rewritten)
                        continue;

                    cmd.SetParameterValue("@Options", options)
                        .SetParameterValue("@ID", id)
                        .ExecuteNonQuery();
                    changed = true;
                }

                return changed;
            }
        }

        public void SetPreloadSettingsIfChanged(Dictionary<string, string?> newsettings)
        {
            if (newsettings == null || newsettings.Count == 0)
                return;

            var settingsHash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(newsettings.OrderBy(x => x.Key)))));
            if (settingsHash == this.ApplicationSettings.PreloadSettingsHash)
                return;

            newsettings = newsettings
                .ToDictionary(x => x.Key.StartsWith("--") ? x.Key : $"--{x.Key}", x => x.Value);

            var currentSettings = this.Settings;
            var filters = currentSettings.Where(x => x.Filter != null).ToDictionary(x => x.Name, x => x.Filter);

            var updatedSettings = currentSettings
                .Where(x => !newsettings.ContainsKey(x.Name))
                .Concat(newsettings.Where(x => x.Value != null).Select(x => new Setting
                {
                    Name = x.Key,
                    Value = x.Value,
                    Filter = filters.GetValueOrDefault(x.Key) ?? ""
                }));

            this.Settings = updatedSettings.ToArray();
            this.ApplicationSettings.PreloadSettingsHash = settingsHash;
        }

        public void LogError(string? backupid, string message, Exception ex)
        {
            lock (m_lock)
            {
                if (!long.TryParse(backupid, out long id))
                    id = -1;

                m_errorcmd.SetParameterValue("@BackupId", id)
                    .SetParameterValue("@Message", message)
                    .SetParameterValue("@Exception", ex?.ToString())
                    .SetParameterValue("@Timestamp", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(DateTime.UtcNow))
                    .ExecuteNonQuery();
            }
        }

        public void ExecuteWithCommand(Action<IDbCommand> f)
        {
            lock (m_lock)
                using (var cmd = m_connection.CreateCommand())
                    f(cmd);
        }

        public Serializable.ImportExportStructure PrepareBackupForExport(IBackup backup)
        {
            var scheduleId = GetScheduleIDsFromTags(new string[] { "ID=" + backup.ID });
            var exportBackup = ((Database.Backup)backup).Clone();
            exportBackup.SetDBPath(GetRelativeDbPath(backup.DBPath));
            // Backup IDs only have a meaning on this server, so the reference is not exported
            exportBackup.RunAfterBackupID = null;
            // The ID ties the backup to the console that manages it here, and a copy is not managed by it
            exportBackup.ExternalID = null;
            return new Serializable.ImportExportStructure()
            {
                CreatedByVersion = UpdaterManager.SelfVersion.Version ?? "Unknown",
                Backup = exportBackup,
                Schedule = scheduleId != null && scheduleId.Any() ? (Schedule?)GetSchedule(scheduleId.First()) : null,
                DisplayNames = SpecialFolders.GetSourceNames(backup)
            };
        }

        public string RegisterTemporaryBackup(IBackup backup, ISchedule? schedule)
        {
            lock (m_lock)
            {
                if (backup == null)
                    throw new ArgumentNullException(nameof(backup));
                if (backup.ID != null)
                    throw new ArgumentException("Backup is already active, cannot make temporary");

                // A temporary backup gets the options of the server as well
                SecretDestinations.RequireSameForNewBackup(Settings, backup.Settings);

                // Detach from input
                var bk = ((Backup)backup).Clone();
                var sc = ((Schedule?)schedule)?.Clone();

                bk.ID = Guid.NewGuid().ToString("D");
                m_temporaryBackups.Add(bk.ID, (bk, sc));

                return bk.ID;
            }
        }

        public void UnregisterTemporaryBackup(IBackup backup)
        {
            lock (m_lock)
                m_temporaryBackups.Remove(backup.ID!); // A registered temporary backup has an ID
            OnBackupChanged(backup.ID);
        }

        public (IBackup Backup, ISchedule? Schedule)? GetTemporaryBackup(string id)
        {
            if (string.IsNullOrEmpty(id))
                return null;

            lock (m_lock)
            {
                if (!m_temporaryBackups.TryGetValue(id, out var b))
                    return null;

                return (b.Backup.Clone(), b.Schedule?.Clone());
            }
        }

        /// <summary>
        /// Gets a copy of each registered temporary backup
        /// </summary>
        public IBackup[] TemporaryBackups
        {
            get
            {
                lock (m_lock)
                    return m_temporaryBackups.Values.Select(x => (IBackup)x.Backup.Clone()).ToArray();
            }
        }

        public ServerSettings ApplicationSettings { get; private set; }

        internal IDictionary<string, string> GetMetadata(long id)
        {
            lock (m_lock)
                return ReadFromDb(
                    (rd) => new KeyValuePair<string, string>(
                        ConvertToString(rd, 0) ?? "",
                        // NOT NULL in the database
                        ConvertToString(rd, 1) ?? ""
                    ),
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""Name"", ""Value"" FROM ""Metadata"" WHERE ""BackupID"" = @Id")
                        .SetParameterValue("@Id", id)
                )
                .ToDictionary((k) => k.Key, (k) => k.Value);
        }

        internal void SetMetadata(IDictionary<string, string> values, long id, IDbTransaction? transaction)
        {
            lock (m_lock)
            {
                var tr = transaction ?? m_connection.BeginTransaction();
                try
                {
                    OverwriteAndUpdateDb(
                        tr,
                        cmd => cmd.SetCommandAndParameters(@"DELETE FROM ""Metadata"" WHERE ""BackupID"" = @Id")
                            .SetParameterValue("@Id", id),
                        values ?? new Dictionary<string, string>(),
                        cmd => cmd.SetCommandAndParameters(@"INSERT INTO ""Metadata"" (""BackupID"", ""Name"", ""Value"") VALUES (@BackupId, @Name, @Value)"),
                        (cmd, f) => cmd.SetParameterValue("@BackupId", id)
                            .SetParameterValue("@Name", f.Key)
                            .SetParameterValue("@Value", f.Value)
                    );

                    if (transaction == null)
                        tr.Commit();
                }
                finally
                {
                    if (transaction == null)
                        tr.Dispose();
                }
            }
        }

        internal IFilter[] GetFilters(long id)
        {
            lock (m_lock)
                return ReadFromDb(
                    (rd) => (IFilter)new Filter()
                    {
                        Order = ConvertToInt64(rd, 0),
                        Include = ConvertToBoolean(rd, 1),
                        Expression = ConvertToString(rd, 2) ?? ""
                    },
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""Order"", ""Include"", ""Expression"" FROM ""Filter"" WHERE ""BackupID"" = @Id ORDER BY ""Order"" ")
                        .SetParameterValue("@Id", id))
                    .ToArray();
        }

        internal void SetFilters(IEnumerable<IFilter> values, long id, IDbTransaction? transaction = null)
        {
            lock (m_lock)
            {
                var tr = transaction ?? m_connection.BeginTransaction();
                try
                {
                    OverwriteAndUpdateDb(
                        tr,
                        cmd => cmd.SetCommandAndParameters(@"DELETE FROM ""Filter"" WHERE ""BackupID"" = @Id")
                            .SetParameterValue("@Id", id),
                        values,
                        cmd => cmd.SetCommandAndParameters(@"INSERT INTO ""Filter"" (""BackupID"", ""Order"", ""Include"", ""Expression"") VALUES (@Id, @Order, @Include, @Expression)"),
                        (cmd, f) => cmd.SetParameterValue("@Id", id)
                            .SetParameterValue("@Order", f.Order)
                            .SetParameterValue("@Include", f.Include)
                            .SetParameterValue("@Expression", f.Expression)
                    );

                    if (transaction == null)
                        tr.Commit();
                }
                finally
                {
                    if (transaction == null)
                        tr.Dispose();
                }
            }
        }

        /// <summary>
        /// Checks if the given value is the password placeholder.
        /// </summary>
        /// <param name="value">The value to check.</param>
        /// <returns><c>true</c> if the value is the password placeholder; otherwise <c>false</c>.</returns>
        public static bool IsPasswordPlaceholder(string? value)
            => string.IsNullOrWhiteSpace(value)
                ? false
                : value.Length > 3 && value.All(c => c == '*');

        /// <summary>
        /// Replaces the value of an option that holds a secret with the password placeholder.
        /// An empty value is kept, as there is no secret to hide and no stored value to restore.
        /// </summary>
        /// <param name="name">The name of the option, with or without leading dashes.</param>
        /// <param name="value">The value of the option.</param>
        /// <returns>The placeholder if the option holds a secret; otherwise the value.</returns>
        public static string? MaskPasswordOption(string? name, string? value)
            => !string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(value) && PasswordFieldNames.Contains(name)
                ? PASSWORD_PLACEHOLDER
                : value;

        /// <summary>
        /// Regular expression to match a URL password mask (3 or more asterisks or %2A)
        /// </summary>
        private static Regex UrlPasswordMaskRegex = new Regex(@"(\*|%2A){3,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>
        /// Checks if the given url contains a password placeholder.
        /// </summary>
        /// <param name="url">The url to check.</param>
        /// <returns><c>true</c> if the value contains a password placeholder; otherwise <c>false</c>.</returns>
        public static bool UrlContainsPasswordPlaceholder(string? url)
            => !string.IsNullOrWhiteSpace(url) && UrlPasswordMaskRegex.IsMatch(url);

        public ISetting[] GetSettings(long id)
        {
            lock (m_lock)
                return ReadFromDb(
                    (rd) => (ISetting)new Setting()
                    {
                        Filter = ConvertToString(rd, 0) ?? "",
                        Name = ConvertToString(rd, 1) ?? "",
                        Value = DecryptSensitiveFields(ConvertToString(rd, 2) ?? "", m_key)
                        //TODO: Attach the argument information
                    },
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""Filter"", ""Name"", ""Value"" FROM ""Option"" WHERE ""BackupID"" = @Id")
                        .SetParameterValue("@Id", id))
                    .ToArray();
        }

        internal void SetSettings(IEnumerable<ISetting> values, long id, IDbTransaction? transaction = null)
        {
            lock (m_lock)
            {
                var tr = transaction ?? m_connection.BeginTransaction();
                try
                {
                    if (m_encryptSensitiveFields)
                        values = values.Select(x => new Setting
                        {
                            Filter = x.Filter,
                            Name = x.Name,
                            Value = EncryptSensitiveFields(x.Name, x.Value, m_key)
                        }).ToList();

                    OverwriteAndUpdateDb(
                        tr,
                        cmd => cmd.SetCommandAndParameters(@"DELETE FROM ""Option"" WHERE ""BackupID"" = @Id")
                            .SetParameterValue("@Id", id),
                        values,
                        cmd => cmd.SetCommandAndParameters(@"INSERT INTO ""Option"" (""BackupID"", ""Filter"", ""Name"", ""Value"") VALUES (@BackupId, @Filter, @Name, @Value)"),
                        (cmd, f) =>
                        {
                            if (IsPasswordPlaceholder(f.Value))
                                throw new Exception("Attempted to save a property with the placeholder password");

                            cmd.SetParameterValue("@BackupId", id)
                                .SetParameterValue("@Filter", f.Filter ?? "")
                                .SetParameterValue("@Name", f.Name ?? "")
                                .SetParameterValue("@Value", f.Value ?? "");
                        }
                    );

                    if (transaction == null)
                        tr.Commit();
                }
                finally
                {
                    if (transaction == null)
                        tr.Dispose();
                }
            }

            if (id == SERVER_SETTINGS_ID || id == ANY_BACKUP_ID)
                SignalSettingsChanged();
        }

        private void SignalSettingsChanged()
        {
            var provider = ServiceProvider;
            if (provider != null)
            {
                try
                {
                    provider?.GetRequiredService<INotificationUpdateService>()?.IncrementLastDataUpdateId();
                    provider?.GetRequiredService<EventPollNotify>()?.SignalNewEvent();
                    provider?.GetRequiredService<EventPollNotify>()?.SignalServerSettingsUpdated();
                    // If throttle options were changed, update now
                    foreach (var task in provider?.GetRequiredService<IQueueRunnerService>()?.GetActiveTasks() ?? [])
                        _ = task.UpdateThrottleSpeedsAsync(ApplicationSettings.UploadSpeedLimit, ApplicationSettings.DownloadSpeedLimit);
                    // If more tasks may run at a time, start them now
                    provider?.GetRequiredService<IQueueRunnerService>()?.StartWaitingTasks();
                    provider?.GetRequiredService<LiveControls>()?.UpdatePowerModeProvider();
                }
                catch (ObjectDisposedException)
                {
                    // The server is stopping and its services are gone, so there is nobody left to tell.
                    // The setting is saved. A thread that is still on its way out, like the update check,
                    // must not take the process down with an unhandled exception here.
                }
            }

            // In case the usage reporter is enabled or disabled, refresh now
            m_startOrStopUsageReporter?.Invoke();
        }


        internal string[] GetSources(long id)
        {
            lock (m_lock)
                return ReadFromDb(
                    (rd) =>
                    {
                        // NOT NULL in the database
                        var s = ConvertToString(rd, 0) ?? "";
                        return EncryptedFieldHelper.IsEncryptedString(s)
                            ? EncryptedFieldHelper.Decrypt(s, m_key)
                            : s;
                    },
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""Path"" FROM ""Source"" WHERE ""BackupID"" = @Id")
                        .SetParameterValue("@Id", id))
                    .ToArray();
        }

        internal void SetSources(IEnumerable<string> values, long id, IDbTransaction transaction)
        {
            lock (m_lock)
            {
                var tr = transaction ?? m_connection.BeginTransaction();
                try
                {
                    OverwriteAndUpdateDb(
                        tr,
                        cmd => cmd.SetCommandAndParameters(@"DELETE FROM ""Source"" WHERE ""BackupID"" = @Id")
                            .SetParameterValue("@Id", id),
                        values,
                        cmd => cmd.SetCommandAndParameters(@"INSERT INTO ""Source"" (""BackupID"", ""Path"") VALUES (@BackupId, @Path)"),
                        (cmd, f) =>
                        {
                            if (SourceMasking.IsSpecialSource(f) && UrlContainsPasswordPlaceholder(SourceMasking.ExtractUrl(f)))
                                throw new Exception("Attempted to save a source with a placeholder password");

                            cmd.SetParameterValue("@BackupId", id)
                            .SetParameterValue("@Path",
                                m_encryptSensitiveFields && SourceMasking.IsSpecialSource(f)
                                    ? EncryptedFieldHelper.Encrypt(f, m_key)
                                    : f);
                        }
                    );

                    if (transaction == null)
                        tr.Commit();
                }
                finally
                {
                    if (transaction == null)
                        tr.Dispose();
                }
            }
        }

        /// <summary>
        /// Gets the IDs of the backups a schedule with the given tags runs, in the order they were created
        /// </summary>
        /// <param name="tags">The tags of the schedule; a single <c>ID=&lt;n&gt;</c> tag names one backup</param>
        /// <returns>The backup IDs</returns>
        public long[] GetBackupIDsForTags(string[]? tags)
        {
            if (tags == null || tags.Length == 0)
                return new long[0];

            if (tags.Length == 1 && tags[0].StartsWith("ID=", StringComparison.Ordinal))
                return new long[] { long.Parse(tags[0].Substring("ID=".Length)) };

            lock (m_lock)
                using (var cmd = m_connection.CreateCommand())
                {
                    var sb = new StringBuilder();

                    // Setting the command clears the parameters, so they are named and set after it
                    for (var i = 0; i < tags.Length; i++)
                    {
                        if (sb.Length != 0)
                            sb.Append(" OR ");
                        sb.Append($@" (',' || ""Tags"" || ',' LIKE '%,' || @Tag{i} || ',%') ");
                    }

                    cmd.SetCommandAndParameters(@"SELECT ""ID"" FROM ""Backup"" WHERE " + sb + @" ORDER BY ""ID""");
                    for (var i = 0; i < tags.Length; i++)
                        cmd.SetParameterValue($"@Tag{i}", tags[i]);

                    return Read(cmd, (rd) => ConvertToInt64(rd, 0)).ToArray();
                }
        }

        public IBackup? GetBackup(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                throw new ArgumentNullException(nameof(id));

            return long.TryParse(id, out long lid) ? GetBackup(lid) : GetTemporaryBackup(id)?.Backup;
        }

        internal IBackup? GetBackup(long id)
        {
            lock (m_lock)
            {
                var bk = ReadFromDb(
                    (rd) => new Backup
                    {
                        ID = ConvertToInt64(rd, 0).ToString(),
                        Name = ConvertToString(rd, 1) ?? "", // NOT NULL in the database
                        Description = ConvertToString(rd, 2),
                        Tags = (ConvertToString(rd, 3) ?? "").Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries),
                        TargetURL = EncryptedFieldHelper.Decrypt(ConvertToString(rd, 4) ?? "", m_key), // NOT NULL in the database
                        DBPath = ResolveDbPath(ConvertToString(rd, 5)),
                        OperationType = Library.Utility.Utility.ParseEnum(ConvertToString(rd, 6), Serialization.OperationType.Backup),
                        Enabled = ConvertToBoolean(rd, 7),
                        RunAfterBackupID = ConvertToString(rd, 8),
                        RunAfterCondition = Library.Utility.Utility.ParseEnum(ConvertToString(rd, 9), Serialization.RunAfterCondition.Success),
                        ConnectionStringID = ConvertToInt64(rd, 10),
                        ExternalID = ConvertToString(rd, 11) is { Length: > 0 } externalId ? externalId : null, // Stored as an empty string if there is none
                    },
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"", ""Name"", ""Description"", ""Tags"", ""TargetURL"", ""DBPath"", ""OperationType"", ""Enabled"", ""RunAfterBackupID"", ""RunAfterCondition"", ""ConnectionStringID"", ""ExternalID"" FROM ""Backup"" WHERE ID = @Id")
                        .SetParameterValue("@Id", id))
                    .FirstOrDefault();

                if (bk != null)
                    bk.LoadChildren(this);

                return bk;
            }
        }

        public ISchedule? GetSchedule(long id)
        {
            lock (m_lock)
            {
                var bk = ReadFromDb(
                    (rd) => new Schedule
                    {
                        ID = ConvertToInt64(rd, 0),
                        Tags = (ConvertToString(rd, 1) ?? "").Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries),
                        Time = ConvertToDateTime(rd, 2),
                        Repeat = ConvertToString(rd, 3),
                        LastRun = ConvertToDateTime(rd, 4),
                        Rule = ConvertToString(rd, 5),
                    },
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"", ""Tags"", ""Time"", ""Repeat"", ""LastRun"", ""Rule"" FROM ""Schedule"" WHERE ID = @Id")
                        .SetParameterValue("@Id", id))
                    .FirstOrDefault();

                return bk;
            }
        }

        public bool IsUnencryptedOrPassphraseStored(long id)
        {
            lock (m_lock)
            {
                var usesEncryption = ReadFromDb(
                    (rd) => ConvertToBoolean(rd, 0),
                    cmd => cmd.SetCommandAndParameters(@"SELECT VALUE != '' FROM ""Option"" WHERE BackupID = @Id AND NAME='encryption-module'")
                        .SetParameterValue("@Id", id))
                    .FirstOrDefault();

                if (!usesEncryption)
                {
                    return true;
                }

                return ReadFromDb(
                    (rd) => ConvertToBoolean(rd, 0),
                    cmd => cmd.SetCommandAndParameters(@"SELECT VALUE != '' FROM ""Option"" WHERE BackupID = @Id AND NAME='passphrase'")
                        .SetParameterValue("@Id", id))
                .FirstOrDefault();
            }
        }

        public long[] GetScheduleIDsFromTags(string[] tags)
        {
            if (tags == null || tags.Length == 0)
                return new long[0];

            lock (m_lock)
                using (var cmd = m_connection.CreateCommand())
                {
                    var sb = new StringBuilder();
                    var parameters = new Dictionary<string, object?>();
                    foreach ((var t, var i) in tags.Select((t, i) => (t, i)))
                    {
                        if (sb.Length != 0)
                            sb.Append(" OR ");
                        sb.Append(@$" (',' || ""Tags"" || ',' LIKE '%,' || @p{i} || ',%') ");
                        parameters.Add($"@p{i}", t);
                    }

                    cmd.SetCommandAndParameters(@"SELECT ""ID"" FROM ""Schedule"" WHERE " + sb);
                    cmd.SetParameterValues(parameters);

                    return Read(cmd, (rd) => ConvertToInt64(rd, 0)).ToArray();
                }
        }

        public void AddOrUpdateBackupAndSchedule(IBackup item, ISchedule? schedule)
        {
            // Checked here as well as in ValidateBackup, as not every caller validates first
            Library.Utility.OAuthServerAllowList.RequireAllowed(FindDisallowedOAuthServer(item));

            // A new backup gets the options of the server, and must not send the secrets in them elsewhere.
            // A change to a backup is checked where it is made, as only there it is known what was entered.
            if (item.ID == null)
                SecretDestinations.RequireSameForNewBackup(Settings, item.Settings);
            AddOrUpdateBackup(item, true, schedule);
        }

        /// <summary>
        /// Finds an OAuth server in a backup that the server was not started with.
        /// The destinations, the sources and the options can all name one.
        /// </summary>
        /// <param name="item">The backup to check</param>
        /// <returns>The OAuth server that is not allowed, or null</returns>
        private static string? FindDisallowedOAuthServer(IBackup item)
        {
            return Library.Utility.OAuthServerAllowList.FindDisallowedInUrl(item.TargetURL)
                ?? item.AdditionalTargetURLs?
                    .Select(x => Library.Utility.OAuthServerAllowList.FindDisallowedInUrl(x.TargetUrl))
                    .FirstOrDefault(x => x != null)
                ?? item.Sources?
                    .Where(SourceMasking.IsSpecialSource)
                    .Select(x => Library.Utility.OAuthServerAllowList.FindDisallowedInUrl(SourceMasking.ExtractUrl(x)))
                    .FirstOrDefault(x => x != null)
                ?? (item.Settings == null
                    ? null
                    : Library.Utility.OAuthServerAllowList.FindDisallowedInOptions(item.Settings.Select(x => new KeyValuePair<string, string?>(x.Name, x.Value))));
        }

        public string? ValidateBackup(IBackup item, ISchedule? schedule)
        {
            if (string.IsNullOrWhiteSpace(item.Name))
                return "Missing a name";

            if (string.IsNullOrWhiteSpace(item.TargetURL))
                return "Missing a target";

            if (FindDisallowedOAuthServer(item) is { } disallowedOAuthServer)
                return Library.Utility.OAuthServerAllowList.GetNotAllowedMessage(disallowedOAuthServer);

            if (UrlContainsPasswordPlaceholder(item.TargetURL))
                return "TargetURL is password placeholder value";
            if (item.Settings != null && item.Settings.Any(x => IsPasswordPlaceholder(x.Value)))
                return "Settings is password placeholder value";
            if (item.AdditionalTargetURLs != null && item.AdditionalTargetURLs.Any(Backup.HasMaskedTargetOption))
                return "Secondary destination option is password placeholder value";

            if (item.Sources == null || item.Sources.Any(x => string.IsNullOrWhiteSpace(x)) || item.Sources.Length == 0)
                return "Invalid source list";

            if (item.Sources.Any(x => SourceMasking.IsSpecialSource(x) && UrlContainsPasswordPlaceholder(SourceMasking.ExtractUrl(x))))
                return "Source is password placeholder value";

            var disabled_encryption = false;
            var passphrase = string.Empty;
            var gpgAsymmetricEncryption = false;
            if (item.Settings != null)
            {
                foreach (var s in item.Settings)

                    if (string.Equals(s.Name, "--no-encryption", StringComparison.OrdinalIgnoreCase))
                        disabled_encryption = string.IsNullOrWhiteSpace(s.Value) || Library.Utility.Utility.ParseBool(s.Value, false);
                    else if (string.Equals(s.Name, "passphrase", StringComparison.OrdinalIgnoreCase))
                        passphrase = s.Value;
                    else if (string.Equals(s.Name, "keep-versions", StringComparison.OrdinalIgnoreCase))
                    {
                        int i;
                        if (!int.TryParse(s.Value, out i) || i <= 0)
                            return "Retention value must be a positive integer";
                    }
                    else if (string.Equals(s.Name, "keep-time", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var ts = Library.Utility.Timeparser.ParseTimeSpan(s.Value);
                            if (ts <= TimeSpan.FromMinutes(5))
                                return "Retention value must be more than 5 minutes";
                        }
                        catch
                        {
                            return "Retention value must be a valid timespan";
                        }
                    }
                    else if (string.Equals(s.Name, "retention-policy", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            Library.Main.Options.ValidateRetentionPolicy(Library.Main.Options.ParseRetentionPolicy(s.Value));
                        }
                        catch (Exception ex)
                        {
                            return $"The value of retention-policy is not valid: {ex.Message}";
                        }
                    }
                    else if (string.Equals(s.Name, "dblock-size", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var ds = Library.Utility.Sizeparser.ParseSize(s.Value);
                            if (ds < 1024 * 1024)
                                return "DBlock size must be at least 1MB";
                        }
                        catch
                        {
                            return "DBlock value must be a valid size string";
                        }
                    }
                    else if (string.Equals(s.Name, "--blocksize", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var ds = Library.Utility.Sizeparser.ParseSize(s.Value);
                            if (ds < 1024 || ds > int.MaxValue)
                                return "The blocksize must be at least 1KB";
                        }
                        catch
                        {
                            return "The blocksize value must be a valid size string";
                        }
                    }
                    else if (string.Equals(s.Name, "--prefix", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(s.Value) && s.Value.Contains("-"))
                            return "The prefix cannot contain hyphens (-)";
                    }
                    else if (string.Equals(s.Name, "--gpg-encryption-command", StringComparison.OrdinalIgnoreCase))
                    {
                        gpgAsymmetricEncryption = string.Equals(s.Value, "--encrypt", StringComparison.OrdinalIgnoreCase);
                    }
            }

            if (item.OperationType == Serialization.OperationType.Sync)
            {
                if (!disabled_encryption)
                    return "Encryption not allowed for sync operations";
            }
            else
            {
                if (!disabled_encryption && !gpgAsymmetricEncryption && string.IsNullOrWhiteSpace(passphrase))
                    return "Missing passphrase";
            }

            if (schedule != null)
            {
                try
                {
                    var ts = Library.Utility.Timeparser.ParseTimeSpan(schedule.Repeat);
                    if (ts <= TimeSpan.FromMinutes(5))
                        return "Schedule repetition time must be more than 5 minutes";
                }
                catch
                {
                    return "Schedule repetition value must be a valid timespan";
                }

            }

            return ValidateRunAfter(item);
        }

        /// <summary>
        /// Checks that the backup a backup runs after exists, and that following
        /// the references from it does not lead back to the backup itself
        /// </summary>
        /// <param name="item">The backup to validate</param>
        /// <returns>The error message, or <c>null</c> if the reference is valid or not set</returns>
        private string? ValidateRunAfter(IBackup item)
        {
            if (string.IsNullOrWhiteSpace(item.RunAfterBackupID))
                return null;

            if (!Enum.IsDefined(item.RunAfterCondition))
                return "The run-after condition is not valid";

            if (item.RunAfterBackupID == item.ID)
                return "A backup cannot run after itself";

            var references = GetRunAfterReferences();
            if (!long.TryParse(item.RunAfterBackupID, NumberStyles.Integer, CultureInfo.InvariantCulture, out var current) || !references.ContainsKey(current))
                return "The backup to run after does not exist";

            // A backup that is not stored yet cannot be referenced, so it cannot be part of a loop
            if (!long.TryParse(item.ID, NumberStyles.Integer, CultureInfo.InvariantCulture, out var self))
                return null;

            // The stored references can only contain a loop if it was made outside this method,
            // so the walk is limited to the number of backups
            for (var i = 0; i < references.Count; i++)
            {
                if (!references.TryGetValue(current, out var next) || next == null)
                    return null;
                if (next.Value == self)
                    return "The backup to run after is itself set to run after this backup";
                current = next.Value;
            }

            return null;
        }

        /// <summary>
        /// Gets the backup that each stored backup runs after
        /// </summary>
        /// <returns>A map from backup ID to the ID of the backup it runs after, or <c>null</c> if it has none</returns>
        private Dictionary<long, long?> GetRunAfterReferences()
        {
            lock (m_lock)
                return ReadFromDb(
                    (rd) => new KeyValuePair<long, long?>(ConvertToInt64(rd, 0), rd.IsDBNull(1) ? null : ConvertToInt64(rd, 1)),
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"", ""RunAfterBackupID"" FROM ""Backup"""))
                    .ToDictionary(x => x.Key, x => x.Value);
        }

        /// <summary>
        /// Gets the IDs of the stored backups that are set to run after a backup
        /// </summary>
        /// <param name="backupId">The ID of the backup the others run after</param>
        /// <returns>The IDs of the backups that run after it, in ID order</returns>
        public string[] GetBackupIDsRunningAfter(string backupId)
        {
            if (!long.TryParse(backupId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
                return [];

            lock (m_lock)
                return ReadFromDb(
                    (rd) => ConvertToInt64(rd, 0).ToString(CultureInfo.InvariantCulture),
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"" FROM ""Backup"" WHERE ""RunAfterBackupID"" = @Id ORDER BY ""ID""")
                        .SetParameterValue("@Id", id))
                    .ToArray();
        }

        /// <summary>
        /// Resolves a DB path, converting relative paths to absolute paths based on the data folder.
        /// </summary>
        /// <param name="dbPath">The DB path to resolve.</param>
        /// <returns>The absolute DB path.</returns>
        public string ResolveDbPath(string? dbPath)
            => DataFolderManager.ResolveDataFolderRelativePath(m_dataFolder, dbPath);

        /// <summary>
        /// Converts an absolute DB path to a relative path if it is under the data folder.
        /// </summary>
        /// <param name="dbPath">The DB path to convert.</param>
        /// <returns>The relative DB path if under the data folder, otherwise the original path.</returns>
        private string GetRelativeDbPath(string? dbPath)
        {
            if (string.IsNullOrWhiteSpace(dbPath) || !Path.IsPathRooted(dbPath))
                return dbPath ?? "";

            var fullDataFolder = Util.AppendDirSeparator(Path.GetFullPath(m_dataFolder));
            var fullDbPath = Path.GetFullPath(dbPath);

            if (fullDbPath.StartsWith(fullDataFolder, Library.Utility.Utility.ClientFilenameStringComparison))
            {
                var relative = fullDbPath.Substring(fullDataFolder.Length);

                // Only store the relative form if it reads back as the same path. ResolveDbPath
                // reinterprets a relative path that begins with the data folder's own path minus
                // its root, so a database placed in a folder of that shape has to stay absolute
                if (string.Equals(ResolveDbPath(relative), fullDbPath, Library.Utility.Utility.ClientFilenameStringComparison))
                    return relative;
            }

            return dbPath;
        }

        public void UpdateBackupDBPath(IBackup item, string path)
        {
            lock (m_lock)
            {
                using (var tr = m_connection.BeginTransaction())
                {
                    using (var cmd = m_connection.CreateCommand(tr, @"UPDATE ""Backup"" SET ""DBPath""= @Dbpath WHERE ""ID""= @Id"))
                    {
                        cmd.SetParameterValue("@Dbpath", GetRelativeDbPath(path))
                            .SetParameterValue("@Id", item.ID)
                            .ExecuteNonQuery();
                        tr.Commit();
                    }
                }
            }

            m_notificationUpdateService?.IncrementLastDataUpdateId();
            m_eventPollNotifyer?.SignalNewEvent();
        }

        /// <summary>
        /// Enables or disables a stored backup. A disabled backup keeps its schedule,
        /// but the scheduler skips it until it is enabled again.
        /// </summary>
        /// <param name="item">The backup to change</param>
        /// <param name="enabled">True to enable the backup, false to disable it</param>
        public void SetBackupEnabled(IBackup item, bool enabled)
        {
            if (item.IsTemporary)
                throw new InvalidOperationException("Cannot enable or disable a temporary backup");

            lock (m_lock)
            {
                using (var tr = m_connection.BeginTransaction())
                {
                    using (var cmd = m_connection.CreateCommand(tr, @"UPDATE ""Backup"" SET ""Enabled""= @Enabled WHERE ""ID""= @Id"))
                    {
                        cmd.SetParameterValue("@Enabled", enabled ? 1 : 0)
                            .SetParameterValue("@Id", item.ID)
                            .ExecuteNonQuery();
                        tr.Commit();
                    }
                }
            }

            item.Enabled = enabled;
            m_notificationUpdateService?.IncrementLastDataUpdateId();
            m_eventPollNotifyer?.SignalNewEvent();
            m_eventPollNotifyer?.SignalBackupListUpdate();
        }

        /// <summary>
        /// Updates the target URL of one or more stored backups in a single transaction
        /// without modifying their schedules or other fields.
        /// </summary>
        /// <param name="updates">The backup and new target URL pairs to save</param>
        public void UpdateBackupTargetUrls(IEnumerable<(IBackup Backup, string TargetUrl)> updates)
        {
            var list = updates.ToList();
            if (list.Count == 0)
                return;

            var parsed = new List<(IBackup Backup, long Id, string TargetUrl)>(list.Count);
            foreach (var (backup, targetUrl) in list)
            {
                if (backup.IsTemporary || !long.TryParse(backup.ID, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) || id <= 0)
                    throw new InvalidOperationException($"Cannot update target URL for backup {backup.ID}");
                if (UrlContainsPasswordPlaceholder(targetUrl))
                    throw new Exception("Attempted to save a backup with the password placeholder");
                Library.Utility.OAuthServerAllowList.RequireAllowedInUrl(targetUrl);

                parsed.Add((backup, id, targetUrl));
            }

            lock (m_lock)
            {
                using (var tr = m_connection.BeginTransaction())
                {
                    using (var cmd = m_connection.CreateCommand(tr, @"UPDATE ""Backup"" SET ""TargetURL""= @TargetUrl WHERE ""ID""= @Id"))
                    {
                        foreach (var (_, id, targetUrl) in parsed)
                        {
                            var updated = cmd.SetParameterValue("@TargetUrl", m_encryptSensitiveFields ? EncryptedFieldHelper.Encrypt(targetUrl, m_key) : targetUrl)
                                .SetParameterValue("@Id", id)
                                .ExecuteNonQuery();
                            if (updated != 1)
                                throw new InvalidOperationException($"Backup {id} not found");
                        }
                    }

                    tr.Commit();
                    m_notificationUpdateService?.IncrementLastDataUpdateId();
                    m_eventPollNotifyer?.SignalNewEvent();
                    m_eventPollNotifyer?.SignalBackupListUpdate();
                }
            }

            foreach (var (backup, _, targetUrl) in parsed)
            {
                backup.TargetURL = targetUrl;
                OnBackupChanged(backup.ID);
            }
        }

        /// <summary>
        /// Gets the IDs of all stored backups that are disabled
        /// </summary>
        /// <returns>The IDs of the disabled backups</returns>
        public HashSet<string> GetDisabledBackupIDs()
        {
            lock (m_lock)
                return ReadFromDb(
                    (rd) => ConvertToInt64(rd, 0).ToString(),
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"" FROM ""Backup"" WHERE ""Enabled"" = 0"))
                    .ToHashSet();
        }

        private void AddOrUpdateBackup(IBackup item, bool updateSchedule, ISchedule? schedule)
        {
            lock (m_lock)
            {
                bool update = item.ID != null;
                if (!update && item.DBPath == null)
                {
                    var folder = m_dataFolder;
                    if (!Directory.Exists(folder))
                        Directory.CreateDirectory(folder);

                    for (var i = 0; i < 100; i++)
                    {
                        var guess = Path.ChangeExtension(CLIDatabaseLocator.GenerateRandomName(), ".sqlite");
                        var fullGuess = Path.GetFullPath(Path.Combine(folder, guess));
                        if (!File.Exists(fullGuess))
                        {
                            ((Backup)item).DBPath = guess;
                            break;
                        }
                    }

                    if (item.DBPath == null)
                        throw new Exception("Unable to generate a unique database file name");
                }

                using (var tr = m_connection.BeginTransaction())
                {
                    OverwriteAndUpdateDb(
                        tr,
                        null,
                        [item],
                        cmd =>
                        {
                            if (update)
                                cmd.SetCommandAndParameters(@"UPDATE ""Backup"" SET ""Name""=@Name, ""Description""=@Description, ""Tags""=@Tags, ""TargetURL""=@TargetUrl, ""OperationType""=@OperationType, ""Enabled""=@Enabled, ""RunAfterBackupID""=@RunAfterBackupID, ""RunAfterCondition""=@RunAfterCondition, ""ConnectionStringID""=@ConnectionStringID WHERE ""ID""=@Id");
                            else
                                cmd.SetCommandAndParameters(@"INSERT INTO ""Backup"" (""Name"", ""ExternalID"", ""Description"", ""Tags"", ""TargetURL"", ""DBPath"", ""OperationType"", ""Enabled"", ""RunAfterBackupID"", ""RunAfterCondition"", ""ConnectionStringID"") VALUES (@Name,@ExternalID,@Description,@Tags,@TargetUrl,@DbPath,@OperationType,@Enabled,@RunAfterBackupID,@RunAfterCondition,@ConnectionStringID)");
                        },
                        (cmd, n) =>
                        {
                            if (UrlContainsPasswordPlaceholder(n.TargetURL))
                                throw new Exception("Attempted to save a backup with the password placeholder");
                            if (update && long.Parse(n.ID!) <= 0) // Only a backup with an ID is updated
                                throw new Exception("Invalid update, cannot update application settings through update method");

                            cmd.SetParameterValue("@Name", n.Name)
                                .SetParameterValue("@Description", n.Description ?? "")
                                .SetParameterValue("@Tags", string.Join(",", n.Tags ?? new string[0]))
                                .SetParameterValue("@TargetUrl", m_encryptSensitiveFields ? EncryptedFieldHelper.Encrypt(n.TargetURL, m_key) : n.TargetURL)
                                .SetParameterValue("@OperationType", n.OperationType.ToString())
                                .SetParameterValue("@Enabled", n.Enabled ? 1 : 0)
                                .SetParameterValue("@RunAfterBackupID", string.IsNullOrWhiteSpace(n.RunAfterBackupID) ? null : long.Parse(n.RunAfterBackupID, CultureInfo.InvariantCulture))
                                .SetParameterValue("@RunAfterCondition", n.RunAfterCondition.ToString())
                                .SetParameterValue("@ConnectionStringID", n.ConnectionStringID);

                            if (update)
                                cmd.SetParameterValue("@Id", item.ID);
                            else
                                cmd.SetParameterValue("@DbPath", GetRelativeDbPath(n.DBPath))
                                    .SetParameterValue("@ExternalID", n.ExternalID ?? "");

                        });

                    if (!update)
                        using (var cmd = m_connection.CreateCommand())
                        {
                            cmd.Transaction = tr;
                            item.ID = cmd.ExecuteScalarInt64(@"SELECT last_insert_rowid();").ToString();
                        }

                    var id = long.Parse(item.ID ?? "-1");
                    if (id <= 0)
                        throw new Exception("Invalid addition, cannot update application settings through update method");

                    SetSources(item.Sources ?? throw new ArgumentException("The backup has no sources"), id, tr);
                    SetSettings(item.Settings, id, tr);
                    SetFilters(item.Filters, id, tr);
                    // Don't update the metadata if no new content is given
                    if (item.Metadata != null)
                        SetMetadata(item.Metadata, id, tr);

                    // Save additional target URLs if present
                    if (item.AdditionalTargetURLs != null)
                        SetBackupTargetUrls(id, item.AdditionalTargetURLs, tr);

                    if (updateSchedule)
                    {
                        var tags = new string[] { "ID=" + item.ID };
                        var existing = GetScheduleIDsFromTags(tags);
                        if (schedule == null && existing.Any())
                            DeleteFromDb("Schedule", existing.First(), tr);
                        else if (schedule != null)
                        {
                            if (existing.Any())
                            {
                                var cur = GetSchedule(existing.First());
                                if (cur != null)
                                {
                                    cur.AllowedDays = schedule.AllowedDays;
                                    cur.Repeat = schedule.Repeat;
                                    cur.Tags = schedule.Tags;
                                    cur.Time = schedule.Time;

                                    schedule = cur;
                                }
                                else
                                {
                                    schedule.ID = -1;
                                }
                            }
                            else
                            {
                                schedule.ID = -1;
                            }

                            schedule.Tags = tags;
                            AddOrUpdateSchedule(schedule, tr);
                        }
                    }

                    tr.Commit();
                    m_notificationUpdateService?.IncrementLastDataUpdateId();
                    m_eventPollNotifyer?.SignalNewEvent();
                    m_eventPollNotifyer?.SignalBackupListUpdate();
                }
            }

            OnBackupChanged(item.ID);
        }

        public void AddOrUpdateSchedule(ISchedule item)
        {
            lock (m_lock)
                using (var tr = m_connection.BeginTransaction())
                {
                    AddOrUpdateSchedule(item, tr);
                    tr.Commit();
                    m_notificationUpdateService?.IncrementLastDataUpdateId();
                    m_eventPollNotifyer?.SignalNewEvent();
                    m_eventPollNotifyer?.SignalBackupListUpdate();
                }
        }

        /// <summary>
        /// Stores the times of a finished run on its schedule. The schedule can be edited or removed
        /// while the run is queued or active, so it is read again and the changes are kept.
        /// </summary>
        /// <param name="queued">The schedule as it was when the run was queued</param>
        /// <param name="nextTime">The time of the next run</param>
        /// <param name="lastRun">The time the run started</param>
        internal void UpdateScheduleAfterRun(ISchedule queued, DateTime nextTime, DateTime lastRun)
        {
            lock (m_lock)
            {
                // The ID of a removed schedule is used again, so the schedule can now belong to another backup
                var current = GetSchedule(queued.ID);
                if (current == null || !(current.Tags ?? []).Intersect(queued.Tags ?? []).Any())
                    return;

                // The next run was calculated from the old schedule, so it does not apply to an edited one
                if (current.Time == queued.Time && current.Repeat == queued.Repeat && current.Rule == queued.Rule)
                    ScheduleClock.SetNextTime(current, nextTime, ApplicationSettings.Timezone);
                current.LastRun = lastRun;
                AddOrUpdateSchedule(current);
            }
        }

        private void AddOrUpdateSchedule(ISchedule item, IDbTransaction tr)
        {
            lock (m_lock)
            {
                bool update = item.ID >= 0;
                OverwriteAndUpdateDb(
                    tr,
                    null,
                    [item],
                    cmd =>
                    {
                        if (update)
                            cmd.SetCommandAndParameters(@"UPDATE ""Schedule"" SET ""Tags""=@Tags, ""Time""=@Time, ""Repeat""=@Repeat, ""LastRun""=@LastRun, ""Rule""=@Rule WHERE ""ID""=@Id");
                        else
                            cmd.SetCommandAndParameters(@"INSERT INTO ""Schedule"" (""Tags"", ""Time"", ""Repeat"", ""LastRun"", ""Rule"") VALUES (@Tags,@Time,@Repeat,@LastRun,@Rule)");
                    },
                    (cmd, n) =>
                    {
                        cmd.SetParameterValue("@Tags", string.Join(",", n.Tags ?? new string[0]))
                            .SetParameterValue("@Time", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(n.Time))
                            .SetParameterValue("@Repeat", n.Repeat)
                            .SetParameterValue("@LastRun", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(n.LastRun))
                            .SetParameterValue("@Rule", n.Rule ?? "");

                        if (update)
                            cmd.SetParameterValue("@Id", item.ID);
                    });

                if (!update)
                    using (var cmd = m_connection.CreateCommand(tr))
                        item.ID = cmd.ExecuteScalarInt64(@"SELECT last_insert_rowid();");
            }
        }

        public void DeleteBackup(long ID)
        {
            if (ID < 0)
                return;

            string[] followers;
            lock (m_lock)
            {
                followers = GetBackupIDsRunningAfter(ID.ToString(CultureInfo.InvariantCulture));
                using (var tr = m_connection.BeginTransaction())
                {
                    var existing = GetScheduleIDsFromTags(new string[] { "ID=" + ID.ToString() });
                    if (existing.Any())
                        DeleteFromDb("Schedule", existing.First(), tr);

                    DeleteFromDb("ErrorLog", ID, "BackupID", tr);
                    DeleteFromDb("Filter", ID, "BackupID", tr);
                    DeleteFromDb("Log", ID, "BackupID", tr);
                    DeleteFromDb("Metadata", ID, "BackupID", tr);
                    DeleteFromDb("Option", ID, "BackupID", tr);
                    DeleteFromDb("Source", ID, "BackupID", tr);

                    // The backups that ran after this one are kept, but lose their trigger
                    using (var cmd = m_connection.CreateCommand(tr, @"UPDATE ""Backup"" SET ""RunAfterBackupID"" = NULL WHERE ""RunAfterBackupID"" = @Id"))
                        cmd.SetParameterValue("@Id", ID).ExecuteNonQuery();

                    DeleteFromDb("Backup", ID, tr);

                    tr.Commit();
                }
            }

            foreach (var follower in followers)
                Library.Logging.Log.WriteInformationMessage(LOGTAG, "RunAfterRemoved", "Backup {0} no longer runs after another backup, because backup {1} was deleted", follower, ID);

            m_notificationUpdateService?.IncrementLastDataUpdateId();
            m_eventPollNotifyer?.SignalNewEvent();
            m_eventPollNotifyer?.SignalBackupListUpdate();
            OnBackupChanged(ID.ToString(CultureInfo.InvariantCulture));
        }

        public void DeleteBackup(IBackup backup)
        {
            if (backup.IsTemporary)
                UnregisterTemporaryBackup(backup);
            else
                DeleteBackup(long.Parse(backup.ID!)); // A stored backup has an ID
        }

        public void DeleteSchedule(long ID)
        {
            if (ID < 0)
                return;

            lock (m_lock)
                DeleteFromDb("Schedule", ID);

            m_notificationUpdateService?.IncrementLastDataUpdateId();
            m_eventPollNotifyer?.SignalNewEvent();
        }

        public void DeleteSchedule(ISchedule schedule)
        {
            DeleteSchedule(schedule.ID);
        }

        public IBackup[] Backups
        {
            get
            {
                lock (m_lock)
                {
                    var lst = ReadFromDb(
                        (rd) => (IBackup)new Backup()
                        {
                            ID = ConvertToInt64(rd, 0).ToString(),
                            Name = ConvertToString(rd, 1) ?? "", // NOT NULL in the database
                            ExternalID = ConvertToString(rd, 2),
                            Description = ConvertToString(rd, 3),
                            Tags = (ConvertToString(rd, 4) ?? "").Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries),
                            TargetURL = EncryptedFieldHelper.Decrypt(ConvertToString(rd, 5) ?? "", m_key), // NOT NULL in the database
                            DBPath = ResolveDbPath(ConvertToString(rd, 6)),
                            OperationType = Library.Utility.Utility.ParseEnum(ConvertToString(rd, 7), Serialization.OperationType.Backup),
                            Enabled = ConvertToBoolean(rd, 8),
                            RunAfterBackupID = ConvertToString(rd, 9),
                            RunAfterCondition = Library.Utility.Utility.ParseEnum(ConvertToString(rd, 10), Serialization.RunAfterCondition.Success),
                            ConnectionStringID = ConvertToInt64(rd, 11),
                        },
                        cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"", ""Name"", ""ExternalID"", ""Description"", ""Tags"", ""TargetURL"", ""DBPath"", ""OperationType"", ""Enabled"", ""RunAfterBackupID"", ""RunAfterCondition"", ""ConnectionStringID"" FROM ""Backup"" "))
                        .ToArray();

                    foreach (var n in lst)
                        n.Metadata = GetMetadata(long.Parse(n.ID!)); // A stored backup has an ID


                    return lst;
                }
            }
        }

        public ISchedule[] Schedules
        {
            get
            {
                lock (m_lock)
                    return ReadFromDb(
                        (rd) => (ISchedule)new Schedule()
                        {
                            ID = ConvertToInt64(rd, 0),
                            Tags = (ConvertToString(rd, 1) ?? "").Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries),
                            Time = ConvertToDateTime(rd, 2),
                            Repeat = ConvertToString(rd, 3),
                            LastRun = ConvertToDateTime(rd, 4),
                            Rule = ConvertToString(rd, 5),
                        },
                        cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"", ""Tags"", ""Time"", ""Repeat"", ""LastRun"", ""Rule"" FROM ""Schedule"" "))
                        .ToArray();
            }
        }


        public IFilter[] Filters
        {
            get { return GetFilters(ANY_BACKUP_ID); }
            set { SetFilters(value, ANY_BACKUP_ID); }
        }

        public ISetting[] Settings
        {
            get { return GetSettings(ANY_BACKUP_ID); }
            set
            {
                // Only a value that changes is checked, so an installation that already
                // holds a server that is not allowed can still change other options.
                // The stored server is refused when an AuthID would be sent to it.
                var stored = GetSettings(ANY_BACKUP_ID)
                    .Where(x => Library.Utility.OAuthServerAllowList.IsOAuthUrlOption(x.Name))
                    .Select(x => x.Value)
                    .ToHashSet();
                Library.Utility.OAuthServerAllowList.RequireAllowed(
                    Library.Utility.OAuthServerAllowList.FindDisallowedInOptions(
                        value.Where(x => !stored.Contains(x.Value)).Select(x => new KeyValuePair<string, string?>(x.Name, x.Value))));

                SetSettings(value, ANY_BACKUP_ID);
            }
        }

        public INotification[] GetNotifications()
        {
            lock (m_lock)
                return ReadFromDb<Notification>(null).Cast<INotification>().ToArray();
        }

        /// <summary>
        /// Reads one notification by its ID
        /// </summary>
        /// <param name="id">The notification ID</param>
        /// <returns>The notification, or <c>null</c> if there is no notification with that ID</returns>
        public INotification? GetNotification(long id)
        {
            lock (m_lock)
                return ReadFromDb<Notification>(cmd => cmd.SetCommandAndParameters(cmd.CommandText + @" WHERE ""ID"" = @Id")
                        .SetParameterValue("@Id", id))
                    .FirstOrDefault();
        }

        public bool DismissNotification(long id)
        {
            lock (m_lock)
            {
                if (!DeleteFromDb(typeof(Notification).Name, id))
                    return false;

                UpdateUnackedNotificationFlags();
            }

            m_notificationUpdateService?.IncrementLastNotificationUpdateId();
            m_eventPollNotifyer?.SignalNewEvent();
            m_eventPollNotifyer?.SignalNotificationUpdate();

            return true;
        }

        /// <summary>
        /// Dismisses all notifications for a backup in one transaction and signals one update
        /// </summary>
        /// <param name="backupId">The ID of the backup</param>
        /// <returns><c>true</c> if any notification was dismissed</returns>
        public bool DismissNotificationsForBackup(string backupId)
        {
            lock (m_lock)
            {
                int deleted;
                using (var tr = m_connection.BeginTransaction())
                using (var cmd = m_connection.CreateCommand(tr))
                {
                    deleted = cmd.SetCommandAndParameters(@"DELETE FROM ""Notification"" WHERE ""BackupID"" = @BackupId")
                        .SetParameterValue("@BackupId", backupId)
                        .ExecuteNonQuery();

                    tr.Commit();
                }

                if (deleted == 0)
                    return false;

                UpdateUnackedNotificationFlags();
            }

            m_notificationUpdateService?.IncrementLastNotificationUpdateId();
            m_eventPollNotifyer?.SignalNewEvent();
            m_eventPollNotifyer?.SignalNotificationUpdate();

            return true;
        }

        /// <summary>
        /// Sets the unacknowledged error and warning flags from the remaining notifications
        /// </summary>
        private void UpdateUnackedNotificationFlags()
        {
            this.ApplicationSettings.UnackedError = HasNotificationOfType(Duplicati.Server.Serialization.NotificationType.Error);
            this.ApplicationSettings.UnackedWarning = HasNotificationOfType(Duplicati.Server.Serialization.NotificationType.Warning);
        }

        private bool HasNotificationOfType(Duplicati.Server.Serialization.NotificationType type)
        {
            // The type is read back with a case-insensitive parse, so match it the same way
            using (var cmd = m_connection.CreateCommand())
                return ExecuteScalarInt64(
                    cmd.SetCommandAndParameters(@"SELECT EXISTS (SELECT 1 FROM ""Notification"" WHERE ""Type"" = @Type COLLATE NOCASE)")
                        .SetParameterValue("@Type", type.ToString()),
                    0) == 1;
        }

        /// <summary>
        /// Reads the notifications only if the caller enumerates them
        /// </summary>
        private IEnumerable<INotification> ReadNotificationsWhenEnumerated()
        {
            foreach (var n in GetNotifications())
                yield return n;
        }

        /// <summary>
        /// Dismisses all notifications in one transaction and signals one update
        /// </summary>
        public void DismissAllNotifications()
        {
            lock (m_lock)
            {
                using (var tr = m_connection.BeginTransaction())
                using (var cmd = m_connection.CreateCommand(tr))
                {
                    cmd.SetCommandAndParameters(@"DELETE FROM ""Notification""")
                        .ExecuteNonQuery();

                    tr.Commit();
                }

                this.ApplicationSettings.UnackedError = false;
                this.ApplicationSettings.UnackedWarning = false;
            }

            m_notificationUpdateService?.IncrementLastNotificationUpdateId();
            m_eventPollNotifyer?.SignalNewEvent();
            m_eventPollNotifyer?.SignalNotificationUpdate();
        }

        public void RegisterNotification(
            Serialization.NotificationType type,
            string title,
            string message,
            Exception? ex,
            string? backupid,
            string action,
            string? logid,
            string? messageid,
            string? logtag,
            Func<INotification, IEnumerable<INotification>, INotification> conflicthandler)
        {
            lock (m_lock)
            {
                var notification = new Notification()
                {
                    ID = -1,
                    Type = type,
                    Title = title,
                    Message = message,
                    Exception = ex == null ? "" : ex.ToString(),
                    BackupID = backupid,
                    Action = action ?? "",
                    Timestamp = DateTime.UtcNow,
                    LogEntryID = logid,
                    MessageID = messageid,
                    MessageLogTag = logtag
                };

                // Most handlers only add the new notification, so read the existing ones only if the handler looks at them
                var conflictResult = conflicthandler(notification, ReadNotificationsWhenEnumerated());
                if (conflictResult == null)
                    return;

                if (conflictResult != notification)
                    DeleteFromDb(typeof(Notification).Name, conflictResult.ID);

                OverwriteAndUpdateDb(null, null, [notification], false);

                if (type == Serialization.NotificationType.Error)
                    ApplicationSettings.UnackedError = true;
                else if (type == Serialization.NotificationType.Warning)
                    ApplicationSettings.UnackedWarning = true;
            }

            m_notificationUpdateService?.IncrementLastNotificationUpdateId();
            m_eventPollNotifyer?.SignalNewEvent();
            m_eventPollNotifyer?.SignalNotificationUpdate();
        }

        /// <summary>
        /// Brings the source paths and filters to the form of <see cref="RawFileName"/> once,
        /// as the local database does with its paths. A character in U+EF80 to U+EFFF that an older version
        /// stored is a real character of the name, which that form writes as its three UTF-8 bytes. A regular
        /// expression is left as it is, as a character in it cannot be replaced by three without changing
        /// what it matches, and so is the URL of a source given as <c>@path|url</c>.
        /// </summary>
        public void RewriteRawFileNames()
        {
            lock (m_lock)
                using (var tr = m_connection.BeginTransaction())
                using (var cmd = m_connection.CreateCommand(tr))
                {
                    var sources = new List<(long RowId, string Path)>();
                    using (var rd = cmd.SetCommandAndParameters(@"SELECT ""rowid"", ""Path"" FROM ""Source""").ExecuteReader())
                        while (rd.Read())
                            if (ConvertToString(rd, 1) is string path && RawFileName.HasEscapes(path))
                                sources.Add((rd.GetInt64(0), path));

                    foreach (var (rowid, path) in sources)
                    {
                        var prefix = SourceMasking.IsSpecialSource(path) ? SourceMasking.ExtractPathPrefix(path) : path;
                        var newPath = RawFileName.FromLegacy(prefix) + path.Substring(prefix.Length);
                        cmd.SetCommandAndParameters(@"UPDATE ""Source"" SET ""Path"" = @Path WHERE ""rowid"" = @RowId")
                            .SetParameterValue("@Path", newPath)
                            .SetParameterValue("@RowId", rowid)
                            .ExecuteNonQuery();
                    }

                    var filters = new List<(long RowId, string Expression)>();
                    using (var rd = cmd.SetCommandAndParameters(@"SELECT ""rowid"", ""Expression"" FROM ""Filter""").ExecuteReader())
                        while (rd.Read())
                            if (ConvertToString(rd, 1) is string expression && RawFileName.HasEscapes(expression)
                                && !(expression.StartsWith("[", StringComparison.Ordinal) && expression.EndsWith("]", StringComparison.Ordinal)))
                                filters.Add((rd.GetInt64(0), expression));

                    foreach (var (rowid, expression) in filters)
                        cmd.SetCommandAndParameters(@"UPDATE ""Filter"" SET ""Expression"" = @Expression WHERE ""rowid"" = @RowId")
                            .SetParameterValue("@Expression", RawFileName.FromLegacy(expression))
                            .SetParameterValue("@RowId", rowid)
                            .ExecuteNonQuery();

                    tr.Commit();
                }

            // Left outside the lock: saving a setting signals the rest of the server
            ApplicationSettings.HasRawFileNames = true;
        }

        //Workaround to clean up the database after invalid settings update
        public void FixInvalidBackupId()
        {
            lock (m_lock)
                using (var tr = m_connection.BeginTransaction())
                using (var cmd = m_connection.CreateCommand(tr))
                {
                    cmd.SetCommandAndParameters(@"DELETE FROM ""Option"" WHERE ""BackupID"" = @BackupId")
                        .SetParameterValue("@BackupId", -1)
                        .ExecuteNonQuery();
                    cmd.SetCommandAndParameters(@"DELETE FROM ""Metadata"" WHERE ""BackupID"" = @BackupId")
                        .SetParameterValue("@BackupId", -1)
                        .ExecuteNonQuery();
                    cmd.SetCommandAndParameters(@"DELETE FROM ""Filter"" WHERE ""BackupID"" = @BackupId")
                        .SetParameterValue("@BackupId", -1)
                        .ExecuteNonQuery();
                    cmd.SetCommandAndParameters(@"DELETE FROM ""Source"" WHERE ""BackupID"" = @BackupId")
                        .SetParameterValue("@BackupId", -1)
                        .ExecuteNonQuery();

                    cmd.SetCommandAndParameters(@"DELETE FROM ""Schedule"" WHERE ""Tags"" = @Tag")
                        .SetParameterValue("@Tag", "ID=-1")
                        .ExecuteNonQuery();
                    tr.Commit();
                }

            // Left outside the lock: saving a setting signals the rest of the server
            ApplicationSettings.FixedInvalidBackupId = true;
        }

        public string[] GetUISettingsSchemes()
        {
            lock (m_lock)
                return ReadFromDb(
                    (rd) => ConvertToString(rd, 0) ?? "",
                    cmd => cmd.SetCommandAndParameters(@"SELECT DISTINCT ""Scheme"" FROM ""UIStorage"""))
                .ToArray();
        }

        public IDictionary<string, string> GetUISettings(string scheme)
        {
            lock (m_lock)
                return ReadFromDb(
                    (rd) => new KeyValuePair<string, string>(
                        ConvertToString(rd, 0) ?? "",
                        ConvertToString(rd, 1) ?? ""
                    ),
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""Key"", ""Value"" FROM ""UIStorage"" WHERE ""Scheme"" = @Scheme")
                        .SetParameterValue("@Scheme", scheme))
                    .GroupBy(x => x.Key)
                    .ToDictionary(x => x.Key, x => x.Last().Value);
        }

        public void SetUISettings(string scheme, IDictionary<string, string?> values, IDbTransaction? transaction = null)
        {
            lock (m_lock)
                using (var tr = transaction == null ? m_connection.BeginTransaction() : null)
                {
                    OverwriteAndUpdateDb(
                        tr,
                        cmd => cmd.SetCommandAndParameters(@"DELETE FROM ""UIStorage"" WHERE ""Scheme"" = @Scheme")
                            .SetParameterValue("@Scheme", scheme),
                        values,
                        cmd => cmd.SetCommandAndParameters(@"INSERT INTO ""UIStorage"" (""Scheme"", ""Key"", ""Value"") VALUES (@Scheme, @Key, @Value)"),
                        (cmd, f) =>
                        {
                            cmd.SetParameterValue("@Scheme", scheme)
                                .SetParameterValue("@Key", f.Key ?? "")
                                .SetParameterValue("@Value", f.Value ?? "");
                        }
                    );

                    if (tr != null)
                        tr.Commit();
                }
        }

        public void UpdateUISettings(string scheme, IDictionary<string, string?> values, IDbTransaction? transaction = null)
        {
            lock (m_lock)
                using (var tr = transaction == null ? m_connection.BeginTransaction() : null)
                {
                    OverwriteAndUpdateDb(
                        tr,
                        cmd => cmd.SetCommandAndParameters(@"DELETE FROM ""UIStorage"" WHERE ""Scheme"" = @Scheme AND ""Key"" IN (@Keys)")
                            .SetParameterValue("@Scheme", scheme)
                            .ExpandInClauseParameter("@Keys", values.Keys),
                        values.Where(x => x.Value != null),
                        cmd => cmd.SetCommandAndParameters(@"INSERT INTO ""UIStorage"" (""Scheme"", ""Key"", ""Value"") VALUES (@Scheme, @Key, @Value)"),
                        (cmd, f) =>
                        {
                            cmd.SetParameterValue("@Scheme", scheme)
                                .SetParameterValue("@Key", f.Key ?? "")
                                .SetParameterValue("@Value", f.Value ?? "");
                        }
                    );

                    if (tr != null)
                        tr.Commit();
                }
        }

        public TempFile[] GetTempFiles()
        {
            lock (m_lock)
                return ReadFromDb<TempFile>(null).ToArray();
        }

        public void DeleteTempFile(long id)
        {
            lock (m_lock)
                DeleteFromDb(typeof(TempFile).Name, id);
        }

        public long RegisterTempFile(string origin, string path, DateTime expires)
        {
            var tempfile = new TempFile()
            {
                Timestamp = DateTime.Now,
                Origin = origin,
                Path = path,
                Expires = expires
            };

            // Runs on the queue runner's worker thread, and reads the row id back in a second
            // statement, so the write and the read of it have to stay together
            lock (m_lock)
                OverwriteAndUpdateDb(null, null, [tempfile], false);

            return tempfile.ID;
        }

        public void PurgeLogData(DateTime purgeDate)
        {
            var t = Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(purgeDate);

            // This runs from a timer, so it is concurrent with everything the server does. While
            // the transaction below is open, no command that does not carry it can run on the
            // connection, and the reads carry none.
            lock (m_lock)
                using (var tr = m_connection.BeginTransaction())
                using (var cmd = m_connection.CreateCommand(tr))
                {
                    cmd.SetCommandAndParameters(@"DELETE FROM ""ErrorLog"" WHERE ""Timestamp"" < @Time")
                        .SetParameterValue("@Time", t)
                        .ExecuteNonQuery();

                    tr.Commit();
                }
        }

        private static DateTime ConvertToDateTime(IDataReader rd, int index)
        {
            var unixTime = ConvertToInt64(rd, index);
            return unixTime == 0 ? new DateTime(0) : Library.Utility.Utility.EPOCH.AddSeconds(unixTime);
        }

        private static bool ConvertToBoolean(IDataReader rd, int index)
        {
            return ConvertToInt64(rd, index) == 1;
        }

        private static string? ConvertToString(IDataReader rd, int index)
        {
            var r = rd.GetValue(index);
            return r == null || r == DBNull.Value ? null : r.ToString();
        }

        private static long ConvertToInt64(IDataReader rd, int index)
        {
            try
            {
                if (!rd.IsDBNull(index))
                    return rd.GetInt64(index);
            }
            catch
            {
            }

            return -1;
        }

        private static long ExecuteScalarInt64(IDbCommand cmd, long defaultValue = -1)
        {
            using (var rd = cmd.ExecuteReader())
                return rd.Read() ? ConvertToInt64(rd, 0) : defaultValue;
        }

        private static string? ExecuteScalarString(IDbCommand cmd)
        {
            using (var rd = cmd.ExecuteReader())
                return rd.Read() ? ConvertToString(rd, 0) : null;

        }

        private object? ConvertToEnum(Type enumType, IDataReader rd, int index, object? @default)
        {
            try
            {
                return Enum.Parse(enumType, ConvertToString(rd, index) ?? string.Empty, true);
            }
            catch
            {
            }

            return @default;
        }

        // Overloaded function for legacy functionality
        private bool DeleteFromDb(string tablename, long id, IDbTransaction? transaction = null)
        {
            return DeleteFromDb(tablename, id, "ID", transaction);
        }

        // New function that allows to delete rows from tables with arbitrary identifier values (e.g. ID or BackupID)
        private bool DeleteFromDb(string tablename, long id, string identifier, IDbTransaction? transaction = null)
        {
            if (transaction == null)
            {
                // Every caller that lands here holds the lock already, but the transaction below
                // is on the shared connection, so it cannot be reached without it
                lock (m_lock)
                    using (var tr = m_connection.BeginTransaction())
                    {
                        var r = DeleteFromDb(tablename, id, tr);
                        tr.Commit();
                        return r;
                    }
            }
            else
            {
                using (var cmd = m_connection.CreateCommand(transaction))
                {
                    cmd.SetCommandAndParameters(string.Format(CultureInfo.InvariantCulture, @"DELETE FROM ""{0}"" WHERE ""{1}""=@Value", tablename, identifier))
                        .SetParameterValue("@Value", id);

                    var r = cmd.ExecuteNonQuery();
                    // Roll back the transaction if more than 1 ID was deleted. Multiple "BackupID" rows being deleted isn't a problem.
                    if (identifier == "ID" && r > 1)
                        throw new Exception(string.Format("Too many records attempted deleted from table {0} for id {1}: {2}", tablename, id, r));
                    return r == 1;
                }
            }
        }

        private static IEnumerable<T> Read<T>(IDbCommand cmd, Func<IDataReader, T> f)
        {
            using (var rd = cmd.ExecuteReader())
                while (rd.Read())
                    yield return f(rd);
        }

        private static IEnumerable<T> Read<T>(IDataReader rd, Func<T> f)
        {
            while (rd.Read())
                yield return f();
        }

        private System.Reflection.PropertyInfo[] GetORMFields<T>()
        {
            var flags =
                System.Reflection.BindingFlags.FlattenHierarchy |
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.Public;

            var supportedPropertyTypes = new Type[] {
                typeof(long),
                typeof(string),
                typeof(bool),
                typeof(DateTime)
            };

            return
                (from n in typeof(T).GetProperties(flags)
                 where supportedPropertyTypes.Contains(n.PropertyType) || n.PropertyType.IsEnum
                 select n).ToArray();
        }

        private IEnumerable<T> ReadFromDb<T>(Action<IDbCommand>? prep)
        {
            var properties = GetORMFields<T>();

            var sql = string.Format(CultureInfo.InvariantCulture,
                @"SELECT ""{0}"" FROM ""{1}""",
                string.Join(@""", """, properties.Select(x => x.Name)),
                typeof(T).Name
            );

            return ReadFromDb((rd) =>
            {
                var item = Activator.CreateInstance<T>();
                for (var i = 0; i < properties.Length; i++)
                {
                    var prop = properties[i];

                    if (prop.PropertyType.IsEnum)
                        prop.SetValue(item, ConvertToEnum(prop.PropertyType, rd, i, Enum.GetValues(prop.PropertyType).GetValue(0)), null);
                    else if (prop.PropertyType == typeof(string))
                        prop.SetValue(item, ConvertToString(rd, i), null);
                    else if (prop.PropertyType == typeof(long))
                        prop.SetValue(item, ConvertToInt64(rd, i), null);
                    else if (prop.PropertyType == typeof(bool))
                        prop.SetValue(item, ConvertToBoolean(rd, i), null);
                    else if (prop.PropertyType == typeof(DateTime))
                        prop.SetValue(item, ConvertToDateTime(rd, i), null);
                }

                return item;
            },
            cmd =>
            {
                cmd.SetCommandAndParameters(sql);
                if (prep != null)
                    prep(cmd);
            });
        }

        private void OverwriteAndUpdateDb<T>(IDbTransaction? transaction, Action<IDbCommand>? deletePrep, IEnumerable<T> values, bool updateExisting)
        {
            var properties = GetORMFields<T>();
            var idfield = properties.FirstOrDefault(x => x.Name == "ID")
                ?? throw new Exception("No ID field found in type " + typeof(T).Name);

            var nonIdProps = properties.Where(x => x.Name != "ID").ToArray();

            string sql;

            if (updateExisting)
            {
                sql = string.Format(
                    @"UPDATE ""{0}"" SET {1} WHERE ""ID""= @Id",
                    typeof(T).Name,
                    string.Join(@", ", nonIdProps.Select(x => @$"""{x.Name}"" = @{x.Name}"))
                );

                properties = properties.Append(idfield).ToArray();
            }
            else
            {

                sql = string.Format(
                    @"INSERT INTO ""{0}"" (""{1}"") VALUES ({2})",
                    typeof(T).Name,
                    string.Join(@""", """, nonIdProps.Select(x => x.Name)),
                    string.Join(@", ", nonIdProps.Select(x => $"@{x.Name}"))
                );
            }

            OverwriteAndUpdateDb(transaction, deletePrep, values,
                cmd => cmd.SetCommandAndParameters(sql),
                (cmd, item) =>
                {
                    foreach (var p in properties)
                    {
                        if (!updateExisting && p == idfield)
                            continue;

                        var val = p.GetValue(item, null);
                        if (val != null)
                        {
                            if (p.PropertyType.IsEnum)
                                val = val.ToString();
                            else if (p.PropertyType == typeof(DateTime))
                                val = Library.Utility.Utility.NormalizeDateTimeToEpochSeconds((DateTime)val);
                        }

                        cmd.SetParameterValue($"@{p.Name}", val);
                    }
                });

            if (!updateExisting && values.Count() == 1 && idfield != null)
                using (var cmd = m_connection.CreateCommand(transaction))
                {
                    cmd.SetCommandAndParameters(@"SELECT last_insert_rowid();");
                    if (idfield.PropertyType == typeof(string))
                        idfield.SetValue(values.First(), ExecuteScalarString(cmd), null);
                    else
                        idfield.SetValue(values.First(), ExecuteScalarInt64(cmd), null);
                }
        }

        private IEnumerable<T> ReadFromDb<T>(Func<IDataReader, T> f, Action<IDbCommand>? prep)
        {
            using (var cmd = m_connection.CreateCommand())
            {
                if (prep != null)
                    prep(cmd);
                return Read(cmd, f).ToArray();
            }
        }

        private void OverwriteAndUpdateDb<T>(IDbTransaction? transaction, Action<IDbCommand>? deletePrep, IEnumerable<T> values, Action<IDbCommand> insertPrep, Action<IDbCommand, T> insert)
        {
            using (var cmd = m_connection.CreateCommand(transaction))
            {
                if (deletePrep != null)
                {
                    deletePrep(cmd);
                    cmd.ExecuteNonQuery();
                }

                insertPrep(cmd);
                foreach (var v in values)
                {
                    insert(cmd, v);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        /// <summary>
        /// Encrypts sensitive fields
        /// </summary>
        /// <param name="fieldName">The fieldname used to determine if it will be encrypted</param>
        /// <param name="fieldValue">The field value</param>
        /// <param name="key">The encryption key</param>
        /// <returns>The encrypted string or the original value</returns>
        private static string? EncryptSensitiveFields(string fieldName, string? fieldValue, EncryptedFieldHelper.KeyInstance? key)
        {
            if (fieldValue != null)
                return _encryptedFields.Contains(fieldName)
                    ? EncryptedFieldHelper.Encrypt(fieldValue, key)
                    : fieldValue;

            return null;
        }

        /// <summary>
        /// Decrypts sensitive fields
        /// </summary>
        /// <param name="fieldValue">The field value</param>
        /// <param name="key">The encryption key</param>
        /// <returns>The decrypted string</returns>
        private static string? DecryptSensitiveFields(string? fieldValue, EncryptedFieldHelper.KeyInstance? key)
        {
            if (fieldValue != null)
                return EncryptedFieldHelper.IsEncryptedString(fieldValue)
                    ? EncryptedFieldHelper.Decrypt(fieldValue, key)
                    : fieldValue;

            return null;
        }

        /// <summary>
        /// Decrypts the URL of a connection string. One that cannot be decrypted with the current key gets
        /// an empty URL, so the user can enter it again, and it does not affect anything but itself.
        /// </summary>
        /// <param name="id">The ID of the connection string</param>
        /// <param name="storedUrl">The URL as it is stored</param>
        /// <returns>The URL, or an empty string if it cannot be read</returns>
        private string DecryptConnectionStringUrl(long id, string storedUrl)
        {
            try
            {
                return EncryptedFieldHelper.Decrypt(storedUrl, m_key);
            }
            catch (Exception ex) when (ex is Library.Interface.SettingsEncryptionKeyMismatchException or Library.Interface.SettingsEncryptionKeyMissingException)
            {
                Library.Logging.Log.WriteWarningMessage(LOGTAG, "ConnectionStringUrlNotReadable", ex, "The URL of the connection string with ID {0} cannot be decrypted with the current settings encryption key, use the key it was saved with or enter the URL again", id);
                return "";
            }
        }

        public ConnectionString[] GetConnectionStrings()
        {
            lock (m_lock)
            {
                return ReadFromDb(cmd =>
                {
                    var cs = new ConnectionString();
                    cs.ID = cmd.GetInt64(0);
                    cs.Name = cmd.GetString(1);
                    cs.Description = cmd.GetString(2);
                    cs.BaseUrl = DecryptConnectionStringUrl(cs.ID, cmd.GetString(3));
                    cs.CreatedAt = Library.Utility.Utility.EPOCH.AddSeconds(cmd.GetInt64(4));
                    cs.UpdatedAt = Library.Utility.Utility.EPOCH.AddSeconds(cmd.GetInt64(5));
                    return cs;
                }, cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"", ""Name"", ""Description"", ""BaseUrl"", ""CreatedAt"", ""UpdatedAt"" FROM ""ConnectionString""")).ToArray();
            }
        }

        public ConnectionString? GetConnectionString(long id)
        {
            lock (m_lock)
            {
                return ReadFromDb(cmd =>
                {
                    var cs = new ConnectionString();
                    cs.ID = cmd.GetInt64(0);
                    cs.Name = cmd.GetString(1);
                    cs.Description = cmd.GetString(2);
                    cs.BaseUrl = DecryptConnectionStringUrl(cs.ID, cmd.GetString(3));
                    cs.CreatedAt = Library.Utility.Utility.EPOCH.AddSeconds(cmd.GetInt64(4));
                    cs.UpdatedAt = Library.Utility.Utility.EPOCH.AddSeconds(cmd.GetInt64(5));
                    return cs;
                }, cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"", ""Name"", ""Description"", ""BaseUrl"", ""CreatedAt"", ""UpdatedAt"" FROM ""ConnectionString"" WHERE ""ID"" = @ID").SetParameterValue("@ID", id)).FirstOrDefault();
            }
        }

        public void AddConnectionString(ConnectionString cs)
        {
            lock (m_lock)
            {
                cs.CreatedAt = DateTime.UtcNow;
                cs.UpdatedAt = DateTime.UtcNow;
                if (UrlContainsPasswordPlaceholder(cs.BaseUrl))
                    throw new ArgumentException("Connection string base URL contains password placeholder");
                Library.Utility.OAuthServerAllowList.RequireAllowedInUrl(cs.BaseUrl);

                var encryptedUrl = m_encryptSensitiveFields ? EncryptedFieldHelper.Encrypt(cs.BaseUrl, m_key) : cs.BaseUrl;

                using (var cmd = m_connection.CreateCommand())
                {
                    cmd.SetCommandAndParameters(@"INSERT INTO ""ConnectionString"" (""Name"", ""Description"", ""BaseUrl"", ""CreatedAt"", ""UpdatedAt"") VALUES (@Name, @Description, @BaseUrl, @CreatedAt, @UpdatedAt)");
                    cmd.SetParameterValue("@Name", cs.Name);
                    cmd.SetParameterValue("@Description", cs.Description);
                    cmd.SetParameterValue("@BaseUrl", encryptedUrl);
                    cmd.SetParameterValue("@CreatedAt", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(cs.CreatedAt));
                    cmd.SetParameterValue("@UpdatedAt", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(cs.UpdatedAt));
                    cmd.ExecuteNonQuery();
                    cs.ID = cmd.ExecuteScalarInt64(@"SELECT last_insert_rowid();");
                }
            }
        }

        public void UpdateConnectionString(ConnectionString cs)
        {
            lock (m_lock)
            {
                cs.UpdatedAt = DateTime.UtcNow;
                if (UrlContainsPasswordPlaceholder(cs.BaseUrl))
                    throw new ArgumentException("Connection string base URL contains password placeholder");
                Library.Utility.OAuthServerAllowList.RequireAllowedInUrl(cs.BaseUrl);

                var encryptedUrl = m_encryptSensitiveFields ? EncryptedFieldHelper.Encrypt(cs.BaseUrl, m_key) : cs.BaseUrl;

                using (var cmd = m_connection.CreateCommand())
                {
                    cmd.SetCommandAndParameters(@"UPDATE ""ConnectionString"" SET ""Name"" = @Name, ""Description"" = @Description, ""BaseUrl"" = @BaseUrl, ""UpdatedAt"" = @UpdatedAt WHERE ""ID"" = @ID");
                    cmd.SetParameterValue("@Name", cs.Name);
                    cmd.SetParameterValue("@Description", cs.Description);
                    cmd.SetParameterValue("@BaseUrl", encryptedUrl);
                    cmd.SetParameterValue("@UpdatedAt", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(cs.UpdatedAt));
                    cmd.SetParameterValue("@ID", cs.ID);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        /// <summary>
        /// Deletes a connection string, unless a backup uses it for its destination or for an additional one.
        /// The check and the delete are done together, so a backup saved at the same time cannot be left
        /// with a connection string that is gone.
        /// </summary>
        /// <param name="id">The ID of the connection string</param>
        /// <returns>The names of the backups that use the connection string, which is deleted if there are none</returns>
        public string[] DeleteConnectionStringIfUnused(long id)
        {
            lock (m_lock)
            {
                // The additional destinations are found through their backup, so a row without one does not count
                var usedBy = ReadFromDb(
                    rd => ConvertToString(rd, 0) ?? "",
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""Name"" FROM ""Backup"" WHERE ""ConnectionStringID"" = @ID OR ""ID"" IN (SELECT ""BackupID"" FROM ""BackupTargetUrl"" WHERE ""ConnectionStringID"" = @ID) ORDER BY ""Name""").SetParameterValue("@ID", id)
                ).ToArray();

                if (usedBy.Length > 0)
                    return usedBy;

                using (var cmd = m_connection.CreateCommand())
                {
                    cmd.SetCommandAndParameters(@"DELETE FROM ""ConnectionString"" WHERE ""ID"" = @ID");
                    cmd.SetParameterValue("@ID", id);
                    cmd.ExecuteNonQuery();
                }

                return usedBy;
            }
        }

        public (string ID, string Name)[] GetBackupsUsingConnectionString(long id)
        {
            lock (m_lock)
            {
                return ReadFromDb(
                    cmd => (cmd.GetInt64(0).ToString(), cmd.GetString(1)),
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"", ""Name"" FROM ""Backup"" WHERE ""ConnectionStringID"" = @ID").SetParameterValue("@ID", id)
                ).ToArray();
            }
        }

        /// <summary>
        /// Gets the additional target URLs for a backup
        /// </summary>
        /// <param name="backupId">The backup ID</param>
        /// <returns>The list of additional target URLs</returns>
        public List<TargetUrlEntry> GetBackupTargetUrls(long backupId)
        {
            lock (m_lock)
            {
                return ReadFromDb(
                    (rd) => new TargetUrlEntry()
                    {
                        ID = ConvertToInt64(rd, 0),
                        BackupID = ConvertToInt64(rd, 1),
                        TargetUrlKey = ConvertToString(rd, 2) ?? "",
                        TargetUrl = EncryptedFieldHelper.Decrypt(ConvertToString(rd, 3) ?? "", m_key),
                        Mode = ConvertToString(rd, 4) ?? "inline",
                        Interval = ConvertToString(rd, 5),
                        ConnectionStringID = ConvertToInt64(rd, 6),
                        Options = ParseOptionsJson(MapTargetOptionValues(ConvertToString(rd, 7) ?? "", value => DecryptTargetOptionValue(value, m_key))),
                        CreatedAt = ConvertToDateTime(rd, 8),
                        UpdatedAt = ConvertToDateTime(rd, 9)
                    },
                    cmd => cmd.SetCommandAndParameters(@"SELECT ""ID"", ""BackupID"", ""TargetUrlKey"", ""TargetURL"", ""Mode"", ""Interval"", ""ConnectionStringID"", ""Options"", ""CreatedAt"", ""UpdatedAt"" FROM ""BackupTargetUrl"" WHERE ""BackupID"" = @Id")
                        .SetParameterValue("@Id", backupId))
                    .ToList();
            }
        }

        /// <summary>
        /// Replaces each value in the stored options of an additional destination.
        /// Values that are null, and options that are not a JSON object, are returned as they are.
        /// </summary>
        /// <param name="json">The options as they are stored</param>
        /// <param name="map">The method that gives the new value for a value; it can return the value it was given to keep it</param>
        /// <returns>The options with the new values</returns>
        public static string MapTargetOptionValues(string json, Func<JsonNode, JsonNode?> map)
        {
            if (string.IsNullOrWhiteSpace(json))
                return json;

            JsonObject? options;
            try
            {
                options = JsonNode.Parse(json) as JsonObject;
            }
            catch (JsonException)
            {
                return json;
            }

            if (options == null)
                return json;

            foreach (var name in options.Select(x => x.Key).ToList())
            {
                var item = options[name];
                if (item == null)
                    continue;

                var mapped = map(item);
                // A node cannot be added to the object it is already in
                if (!ReferenceEquals(mapped, item))
                    options[name] = mapped;
            }

            return options.ToJsonString();
        }

        /// <summary>
        /// Checks if a value in the stored options of an additional destination is encrypted
        /// </summary>
        /// <param name="value">The value as it is stored</param>
        /// <param name="encrypted">The encrypted text, if the value is encrypted</param>
        /// <returns><c>true</c> if the value is encrypted; <c>false</c> otherwise</returns>
        public static bool IsEncryptedTargetOptionValue(JsonNode value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? encrypted)
        {
            if (value is JsonValue item && item.TryGetValue<string>(out var text) && EncryptedFieldHelper.IsEncryptedString(text))
            {
                encrypted = text;
                return true;
            }

            encrypted = null;
            return false;
        }

        /// <summary>
        /// Encrypts a value in the options of an additional destination, unless it already is encrypted.
        /// The JSON text of the value is encrypted, so a number, or text inside an object or an array,
        /// is protected as well and gets its type back when it is decrypted.
        /// </summary>
        /// <param name="value">The value to encrypt</param>
        /// <param name="key">The key to encrypt with</param>
        /// <returns>The encrypted value</returns>
        private static JsonNode EncryptTargetOptionValue(JsonNode value, EncryptedFieldHelper.KeyInstance? key)
            => IsEncryptedTargetOptionValue(value, out _)
                ? value
                : JsonValue.Create(EncryptedFieldHelper.Encrypt(value.ToJsonString(), key));

        /// <summary>
        /// Decrypts a value in the stored options of an additional destination, unless it is not encrypted
        /// </summary>
        /// <param name="value">The value as it is stored</param>
        /// <param name="key">The key to decrypt with</param>
        /// <returns>The value that was encrypted</returns>
        private static JsonNode? DecryptTargetOptionValue(JsonNode value, EncryptedFieldHelper.KeyInstance? key)
        {
            if (!IsEncryptedTargetOptionValue(value, out var encrypted))
                return value;

            var json = EncryptedFieldHelper.Decrypt(encrypted, key);
            return json == null ? null : JsonNode.Parse(json);
        }

        /// <summary>
        /// Parses the options JSON string into a dictionary
        /// </summary>
        /// <param name="json">The JSON string</param>
        /// <returns>The dictionary or null if empty</returns>
        private static Dictionary<string, object>? ParseOptionsJson(string? json)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(json))
                    return JsonSerializer.Deserialize<Dictionary<string, object>>(json);
            }
            catch
            {
            }

            return null;
        }

        /// <summary>
        /// Sets the additional target URLs for a backup
        /// </summary>
        /// <param name="backupId">The backup ID</param>
        /// <param name="targets">The target URLs to set</param>
        /// <param name="transaction">The database transaction</param>
        internal void SetBackupTargetUrls(long backupId, IEnumerable<ITargetUrlEntry> targets, IDbTransaction? transaction = null)
        {
            lock (m_lock)
            {
                var tr = transaction ?? m_connection.BeginTransaction();
                try
                {
                    // Delete existing entries
                    using (var cmd = m_connection.CreateCommand(tr))
                        cmd.SetCommandAndParameters(@"DELETE FROM ""BackupTargetUrl"" WHERE ""BackupID"" = @Id")
                            .SetParameterValue("@Id", backupId)
                            .ExecuteNonQuery();

                    // Insert new entries
                    var now = DateTime.UtcNow;
                    foreach (var target in targets)
                    {
                        if (UrlContainsPasswordPlaceholder(target.TargetUrl))
                            throw new Exception("Attempted to save a target URL with the password placeholder");

                        var encryptedUrl = m_encryptSensitiveFields
                            ? EncryptedFieldHelper.Encrypt(target.TargetUrl, m_key)
                            : target.TargetUrl;

                        // The options can hold passwords, so their values are encrypted. Each value is encrypted
                        // by itself, as an earlier version reads the options as JSON and drops what it cannot parse.
                        // A value can be a number or hold other values, so it is the JSON text of the value that is encrypted.
                        var optionsJson = target.Options != null
                            ? JsonSerializer.Serialize(target.Options)
                            : null;
                        if (optionsJson != null && m_encryptSensitiveFields)
                            optionsJson = MapTargetOptionValues(optionsJson, value => EncryptTargetOptionValue(value, m_key));

                        using (var cmd = m_connection.CreateCommand(tr))
                        {
                            cmd.SetCommandAndParameters(@"INSERT INTO ""BackupTargetUrl"" (""BackupID"", ""TargetUrlKey"", ""TargetURL"", ""Mode"", ""Interval"", ""ConnectionStringID"", ""Options"", ""CreatedAt"", ""UpdatedAt"") VALUES (@BackupId, @TargetUrlKey, @TargetUrl, @Mode, @Interval, @ConnectionStringID, @Options, @CreatedAt, @UpdatedAt)");
                            cmd.SetParameterValue("@BackupId", backupId);
                            cmd.SetParameterValue("@TargetUrlKey", target.TargetUrlKey);
                            cmd.SetParameterValue("@TargetUrl", encryptedUrl);
                            cmd.SetParameterValue("@Mode", target.Mode);
                            cmd.SetParameterValue("@Interval", target.Interval);
                            cmd.SetParameterValue("@ConnectionStringID", target.ConnectionStringID);
                            cmd.SetParameterValue("@Options", optionsJson);
                            cmd.SetParameterValue("@CreatedAt", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(now));
                            cmd.SetParameterValue("@UpdatedAt", Library.Utility.Utility.NormalizeDateTimeToEpochSeconds(now));
                            cmd.ExecuteNonQuery();
                        }
                    }

                    if (transaction == null)
                    {
                        tr.Commit();
                        tr.Dispose();
                    }
                }
                catch
                {
                    if (transaction == null)
                        tr.Dispose();
                    throw;
                }
            }
        }

        #region IDisposable implementation
        public void Dispose()
        {
            try { ApplicationSettings?.ReleaseCertificates(); }
            catch { }

            try { m_errorcmd?.Dispose(); }
            catch { }

            try { m_connection?.Dispose(); }
            catch { }
        }
        #endregion
    }

}

