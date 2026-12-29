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
using System.Diagnostics.CodeAnalysis;
using Duplicati.Library.RestAPI;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Exceptions;

namespace Duplicati.WebserverCore.Services;

/// <summary>
/// Provides methods for handling stored backups
/// </summary>
/// <param name="connection">The database connection used to access backup information.</param>
public class BackupListService(Connection connection) : IBackupListService
{
    /// <inheritdoc/>
    public CreateBackupDto Add(BackupAndScheduleInputDto data, bool temporary, bool existingDb)
    {
        try
        {
            if (data.Backup == null)
                throw new BadRequestException("Data object had no backup entry");

            var filters = data.Backup.Filters ?? Array.Empty<Dto.BackupAndScheduleInputDto.FilterInputDto>();
            var settings = data.Backup.Settings ?? Array.Empty<Dto.BackupAndScheduleInputDto.SettingInputDto>();

            var backup = new Backup()
            {
                ID = null,
                Name = data.Backup.Name ?? "",
                Description = data.Backup.Description ?? "",
                Tags = data.Backup.Tags,
                TargetURL = data.Backup.TargetURL ?? "",
                ConnectionStringID = data.Backup.ConnectionStringID ?? -1,
                OperationType = data.Backup.OperationType ?? Server.Serialization.OperationType.Backup,
                Enabled = data.Backup.Enabled ?? true,
                RunAfterBackupID = string.IsNullOrWhiteSpace(data.Backup.RunAfterBackupID) ? null : data.Backup.RunAfterBackupID,
                RunAfterCondition = data.Backup.RunAfterCondition ?? Server.Serialization.RunAfterCondition.Success,
                Sources = data.Backup.Sources ?? [],
                Settings = settings.Select(x => new Setting()
                {
                    Name = x.Name,
                    Value = x.Value,
                    Filter = x.Filter
                }).ToArray(),
                Filters = filters.Select(x => new Filter()
                {
                    Order = x.Order,
                    Include = x.Include,
                    Expression = x.Expression
                }).ToArray(),
                Metadata = data.Backup.Metadata ?? new Dictionary<string, string>(),
                AdditionalTargetURLs = data.Backup.AdditionalTargetURLs?.Select(x => new TargetUrlEntry
                {
                    TargetUrlKey = x.UrlKey ?? Guid.NewGuid().ToString("D"),
                    TargetUrl = x.TargetUrl,
                    Mode = x.Mode ?? "inline",
                    Interval = x.Interval,
                    ConnectionStringID = x.ConnectionStringID,
                    Options = x.Options
                }).ToList() ?? new List<TargetUrlEntry>()
            };

            if (backup.ConnectionStringID > 0)
            {
                var cs = connection.GetConnectionString(backup.ConnectionStringID);
                if (cs != null)
                {
                    backup.TargetURL = QuerystringMasking.Unmask(backup.TargetURL, cs.BaseUrl);
                }
            }

            var schedule = data.Schedule == null ? null : new Schedule()
            {
                ID = data.Schedule.ID,
                Tags = data.Schedule.Tags,
                Time = data.Schedule.Time ?? new DateTime(0),
                Repeat = data.Schedule.Repeat,
                LastRun = data.Schedule.LastRun ?? new DateTime(0),
                Rule = data.Schedule.Rule,
                AllowedDays = data.Schedule.AllowedDays
            };

            string assignedId;
            if (temporary)
            {
                using (var tf = new Library.Utility.TempFile())
                    backup.SetDBPath(tf);

                assignedId = connection.RegisterTemporaryBackup(backup, schedule);
            }
            else
            {
                if (existingDb && string.IsNullOrWhiteSpace(data.Backup.DBPath))
                    throw new Exception("Unable to find remote db path?");

                lock (connection.m_lock)
                {
                    if (existingDb)
                    {
                        // The path is the database the commandline uses for the destination, which can be
                        // shared, or the database an imported configuration names, which must be free.
                        // The check is under the lock the backup is saved under, so two requests
                        // cannot both get the database
                        var cliPath = Library.Main.CLIDatabaseLocator.GetDatabasePathForCLI(backup.TargetURL, null, false, false, false);
                        backup.SetDBPath(string.Equals(cliPath, data.Backup.DBPath, Library.Utility.Utility.ClientFilenameStringComparison)
                            ? cliPath
                            : GetFreeDatabasePath(data.Backup.DBPath, backup));
                    }

                    if (connection.Backups.Any(x => x.Name.Equals(data.Backup.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new ConflictException($"There already exists a backup with the name: {data.Backup.Name}");

                    var err = connection.ValidateBackup(backup, schedule);
                    if (!string.IsNullOrWhiteSpace(err))
                        throw new BadRequestException(err);

                    connection.AddOrUpdateBackupAndSchedule(backup, schedule);
                    assignedId = backup.ID!;
                }
            }

            return new Dto.CreateBackupDto(assignedId, temporary);
        }
        catch (Exception ex)
        {
            if (data == null)
                throw new BadRequestException($"Data object was null: {ex.Message}");

            if (ex is UserReportedHttpException)
                throw;

            throw new ServerErrorException($"Unable to save schedule or backup object: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public ImportBackupOutputDto Import(bool cmdline, bool import_metadata, bool direct, bool temporary, string passphrase, string tempfile, Dictionary<string, string>? replace_settings, bool expand_env_vars = false, string? global_options = null, bool keep_database_path = false)
    {
        var globalOptions = ParseGlobalOptionsImport(global_options);
        if (globalOptions == GlobalOptionsImport.Apply && !direct)
            throw new BadRequestException("Global options can only be applied when the backup is imported directly");
        // The database of a temporary backup is deleted with it
        if (keep_database_path && temporary)
            throw new BadRequestException("A temporary backup cannot use an existing database");

        try
        {
            if (cmdline)
                throw new BadRequestException("Import from commandline not yet implemented");

            var ipx = BackupImportExportHandler.LoadConfiguration(tempfile, import_metadata, () => passphrase, keep_database_path);

            // The variables are in the configuration file; values given to replace are used as they are
            if (expand_env_vars)
            {
                ExpandEnvironmentVariables(ipx.Backup);
                foreach (var setting in ipx.GlobalSettings ?? [])
                    setting.Value = ExpandValue(setting.Value);
            }

            if (globalOptions == GlobalOptionsImport.Merge)
                MergeGlobalOptions(ipx.Backup, ipx.GlobalSettings);

            if (replace_settings != null)
            {
                foreach (var kvp in replace_settings.Where(k => k.Value != null && k.Key.StartsWith("settings.", StringComparison.OrdinalIgnoreCase)).ToDictionary(k => k.Key.Substring("settings.".Length), v => v.Value))
                {
                    var setting = ipx.Backup.Settings?.FirstOrDefault(x => string.Equals(x.Name, kvp.Key, StringComparison.OrdinalIgnoreCase));
                    if (setting == null)
                    {
                        ipx.Backup.Settings = (ipx.Backup.Settings ?? []).Append(new Duplicati.Server.Serialization.Implementations.Setting { Name = kvp.Key, Value = kvp.Value, Filter = string.Empty }).ToArray();
                    }
                    else
                    {
                        setting.Value = kvp.Value;
                    }
                }

                if (replace_settings.TryGetValue("name", out var name) && !string.IsNullOrWhiteSpace(name))
                    ipx.Backup.Name = name;
                if (replace_settings.TryGetValue("targeturl", out var url) && !string.IsNullOrWhiteSpace(url))
                    ipx.Backup.TargetURL = url;
                if (replace_settings.TryGetValue("dbpath", out var dbpath) && !string.IsNullOrWhiteSpace(dbpath))
                    ipx.Backup.SetDBPath(dbpath);
                if (replace_settings.TryGetValue("description", out var desc) && !string.IsNullOrWhiteSpace(desc))
                    ipx.Backup.Description = desc;
                if (replace_settings.TryGetValue("sources", out var sources) && !string.IsNullOrWhiteSpace(sources))
                    ipx.Backup.Sources = sources.Split([Path.PathSeparator], StringSplitOptions.RemoveEmptyEntries);
            }

            if (direct)
            {
                string? assignedId;
                lock (connection.m_lock)
                {
                    // The check is under the lock the backup is saved under, so two imports cannot
                    // both get the database
                    if (keep_database_path)
                        ipx.Backup.SetDBPath(GetFreeDatabasePath(ipx.Backup.DBPath, ipx.Backup));

                    var basename = ipx.Backup.Name;
                    var c = 0;
                    while (c++ < 100 && connection.Backups.Any(x => x.Name.Equals(ipx.Backup.Name, StringComparison.OrdinalIgnoreCase)))
                        ipx.Backup.Name = basename + " (" + c.ToString() + ")";

                    if (connection.Backups.Any(x => x.Name.Equals(ipx.Backup.Name, StringComparison.OrdinalIgnoreCase)))
                        throw new BadRequestException("There already exists a backup with that name");

                    var err = connection.ValidateBackup(ipx.Backup, ipx.Schedule);
                    if (!string.IsNullOrWhiteSpace(err))
                        throw new BadRequestException(err);

                    if (temporary)
                        assignedId = connection.RegisterTemporaryBackup(ipx.Backup, ipx.Schedule);
                    else
                    {
                        connection.AddOrUpdateBackupAndSchedule(ipx.Backup, ipx.Schedule);
                        assignedId = ipx.Backup.ID;
                    }

                    if (globalOptions == GlobalOptionsImport.Apply)
                        ApplyGlobalOptions(ipx.GlobalSettings);
                }

                return new ImportBackupOutputDto(assignedId, null);
            }
            else
            {
                // The backup is not saved here; the database is checked again when it is
                if (keep_database_path)
                    ipx.Backup.SetDBPath(GetFreeDatabasePath(ipx.Backup.DBPath, ipx.Backup));

                return new ImportBackupOutputDto(null, ipx);
            }
        }
        catch (Exception ex)
        {
            connection.LogError("", "Failed to import backup", ex);
            throw new ServerErrorException($"Failed to import backup: {ex.Message}");
        }
    }

    /// <summary>
    /// Checks that a new backup can use the existing local database it names
    /// </summary>
    /// <param name="path">The stored path to the database; a relative path is relative to the data folder</param>
    /// <param name="backup">The new backup, which can name another database with its "--dbpath" option</param>
    /// <returns>The full path to store for the backup, or null to store a new one, when the option names the database and there is none at the stored path</returns>
    private string? GetFreeDatabasePath(string? path, Duplicati.Server.Serialization.Interface.IBackup backup)
    {
        // The option decides which database the backup uses, as in Runner.GetEffectiveDBPath,
        // so that is the database that has to be there
        var option = backup.Settings?.FirstOrDefault(x => string.Equals(x.Name, "--dbpath", StringComparison.OrdinalIgnoreCase))?.Value;
        var hasOption = !string.IsNullOrWhiteSpace(option);
        if (hasOption)
            CheckDatabaseIsFree(Path.GetFullPath(option!)); // Checked to have a value above

        if (string.IsNullOrWhiteSpace(path))
        {
            if (hasOption)
                return null;
            throw new BadRequestException("The configuration does not name a local database");
        }

        var fullPath = Path.GetFullPath(connection.ResolveDbPath(path));
        if (hasOption && !File.Exists(fullPath))
            return null;

        CheckDatabaseIsFree(fullPath);
        return fullPath;
    }

    /// <summary>
    /// Checks that a local database exists and that no backup uses it
    /// </summary>
    /// <param name="fullPath">The full path to the database</param>
    private void CheckDatabaseIsFree(string fullPath)
    {
        if (!File.Exists(fullPath))
            throw new BadRequestException($"The local database does not exist, or the server has no access to it: {fullPath}");

        // Two backups that write to the same database would break each other
        var user = connection.Backups.Select(x => connection.GetBackup(x.ID!) ?? x).FirstOrDefault(x =>
            new[] { x.DBPath, Runner.GetEffectiveDBPath(x) }.Any(p => !string.IsNullOrWhiteSpace(p)
                && string.Equals(Path.GetFullPath(p), fullPath, Library.Utility.Utility.ClientFilenameStringComparison)));
        if (user != null)
            throw new BadRequestException($"The local database is already used by the backup \"{user.Name}\": {fullPath}");
    }

    /// <summary>
    /// What an import does with the global advanced options in the configuration
    /// </summary>
    private enum GlobalOptionsImport
    {
        /// <summary>The options are not used</summary>
        Ignore,
        /// <summary>The options the backup does not set itself are added to the backup</summary>
        Merge,
        /// <summary>The options are set as global options of this server</summary>
        Apply
    }

    /// <summary>
    /// Parses the global_options value of an import
    /// </summary>
    /// <param name="value">The value, or null for the default</param>
    /// <returns>What to do with the global options</returns>
    private static GlobalOptionsImport ParseGlobalOptionsImport(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return GlobalOptionsImport.Ignore;
        if (Enum.TryParse<GlobalOptionsImport>(value, true, out var result) && Enum.IsDefined(result) && !int.TryParse(value, out _))
            return result;
        throw new BadRequestException($"Invalid value for global_options: {value}");
    }

    /// <summary>
    /// Adds the global options to the backup's settings. An option the backup sets itself keeps the
    /// backup's value, as it does when the backup runs with the global options of a server.
    /// </summary>
    /// <param name="backup">The imported backup</param>
    /// <param name="globalSettings">The global options from the configuration</param>
    private static void MergeGlobalOptions(Backup backup, IEnumerable<Duplicati.Server.Serialization.Interface.ISetting>? globalSettings)
    {
        static string OptionName(string name) => name.StartsWith("--", StringComparison.Ordinal) ? name.Substring(2) : name;

        var settings = (backup.Settings ?? []).ToList();
        var names = settings.Select(x => OptionName(x.Name)).ToHashSet();
        foreach (var setting in globalSettings ?? [])
            if (!string.IsNullOrWhiteSpace(setting.Name) && names.Add(OptionName(setting.Name)))
                settings.Add(new Setting { Name = setting.Name, Value = setting.Value, Filter = setting.Filter ?? string.Empty });

        backup.Settings = settings.ToArray();
    }

    /// <summary>
    /// Sets the global options as global options of this server. An option the server already has
    /// gets the imported value; the other global options of the server are kept.
    /// </summary>
    /// <param name="globalSettings">The global options from the configuration</param>
    private void ApplyGlobalOptions(IEnumerable<Duplicati.Server.Serialization.Interface.ISetting>? globalSettings)
    {
        var imported = (globalSettings ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x.Name) && x.Name.StartsWith("--", StringComparison.Ordinal))
            .ToList();
        if (imported.Count == 0)
            return;

        var settings = connection.Settings.ToList();
        foreach (var setting in imported)
        {
            var existing = settings.FirstOrDefault(x => string.Equals(x.Name, setting.Name, StringComparison.OrdinalIgnoreCase));
            if (existing == null)
                settings.Add(new Setting { Name = setting.Name, Value = setting.Value, Filter = setting.Filter ?? string.Empty });
            else
                existing.Value = setting.Value;
        }

        connection.Settings = settings.ToArray();
    }

    /// <summary>
    /// Expands the %VAR% environment variables in a value with the environment of the server
    /// </summary>
    /// <param name="value">The value</param>
    /// <returns>The expanded value</returns>
    [return: NotNullIfNotNull(nameof(value))]
    private static string? ExpandValue(string? value)
        => string.IsNullOrEmpty(value) ? value : Environment.ExpandEnvironmentVariables(value);

    /// <summary>
    /// Expands the %VAR% environment variables in an imported configuration with the environment of
    /// the server, so an exported configuration can be used as a template. Only the %VAR% syntax is
    /// expanded, so a $ in a password or a URL is never changed, and a variable that is not defined
    /// is left as it is.
    /// </summary>
    /// <param name="backup">The imported backup</param>
    private static void ExpandEnvironmentVariables(Backup backup)
    {
        [return: NotNullIfNotNull(nameof(value))]
        static string? Expand(string? value) => ExpandValue(value);

        backup.Name = Expand(backup.Name);
        backup.Description = Expand(backup.Description);
        backup.TargetURL = Expand(backup.TargetURL);
        if (backup.Sources != null)
            backup.Sources = backup.Sources.Select(x => Expand(x)).ToArray();
        foreach (var setting in backup.Settings ?? [])
            setting.Value = Expand(setting.Value);
        foreach (var filter in backup.Filters ?? [])
            filter.Expression = Expand(filter.Expression);
        foreach (var target in backup.AdditionalTargetURLs ?? [])
            target.TargetUrl = Expand(target.TargetUrl);
    }

    /// <inheritdoc/>
    public IEnumerable<BackupAndScheduleOutputDto> List(string? orderBy)
    {
        var schedules = connection.Schedules;
        var backups = connection.Backups.AsEnumerable();

        IEnumerable<Dto.BackupAndScheduleOutputDto> ApplySorting(IEnumerable<Dto.BackupAndScheduleOutputDto> backups, string sort)
        {
            var asc = true;
            sort = sort.ToLowerInvariant().Trim();
            if (sort.StartsWith("-"))
            {
                asc = false;
                sort = sort.Substring(1);
            }
            else if (sort.StartsWith("+"))
            {
                asc = true;
                sort = sort.Substring(1);
            }

            Func<Dto.BackupAndScheduleOutputDto, object?>? selector = sort switch
            {
                "name" => x => x.Backup.Name,
                "id" => x =>
                {
                    if (long.TryParse(x.Backup.ID, out var id))
                        return id;
                    return -1;
                }
                ,
                "lastrun" => x =>
                {
                    // The serialized dates sort as text, so the types can be mixed
                    return Server.Serialization.LastRunMetadata.GetStarted(x.Backup.Metadata, x.Backup.OperationType);
                }
                ,
                "nextrun" => x => x.Schedule?.Time,
                "schedule" => x => string.IsNullOrWhiteSpace(x.Schedule?.Repeat) && string.IsNullOrWhiteSpace(x.Backup.RunAfterBackupID),
                "backend" => x => Library.Utility.Utility.GuessScheme(x.Backup.TargetURL),
                "sourcesize" => x =>
                {
                    if (x.Backup.Metadata == null)
                        return null;
                    x.Backup.Metadata.TryGetValue("SourceFilesSize", out var res);
                    if (long.TryParse(res, out var l))
                        return l;
                    return null;
                }
                ,
                "destinationsize" => x =>
                {
                    if (x.Backup.Metadata == null)
                        return null;
                    x.Backup.Metadata.TryGetValue("TargetFilesSize", out var res);
                    if (long.TryParse(res, out var l))
                        return l;
                    return null;
                }
                ,
                "duration" => x =>
                {
                    if (x.Backup.Metadata == null)
                        return null;
                    x.Backup.Metadata.TryGetValue("LastBackupDuration", out var res);
                    return res;
                }
                ,
                _ => null
            };

            // Ignore unknown sort fields
            if (selector != null)
            {
                if (backups is IOrderedEnumerable<Dto.BackupAndScheduleOutputDto> backupsOrdered)
                {
                    return asc
                        ? backupsOrdered.ThenBy(selector)
                        : backupsOrdered.ThenByDescending(selector);
                }
                else
                {
                    return asc
                        ? backups.OrderBy(selector)
                        : backups.OrderByDescending(selector);
                }
            }

            return backups;
        }

        var all = backups.Select(n =>
        {
            // The list of jobs is read without the secondary destinations, which the restore page offers
            if (!n.IsTemporary && long.TryParse(n.ID, out var backupId))
                n.AdditionalTargetURLs = connection.GetBackupTargetUrls(backupId);

            // Mask passwords in target URLs, their options, sources and settings, same as the single-backup GET
            n.MaskSensitiveInformation();
            return new
            {
                IsUnencryptedOrPassphraseStored = connection.IsUnencryptedOrPassphraseStored(long.Parse(n.ID!)), // A stored backup has an ID
                Backup = n,
                Schedule = schedules.FirstOrDefault(x => x.Tags != null && x.Tags.Contains("ID=" + n.ID))
            };
        });

        var res = all.Select(x => new Dto.BackupAndScheduleOutputDto()
        {
            Backup = new Dto.BackupDto()
            {
                ID = x.Backup.ID!, // A stored backup has an ID
                ExternalID = x.Backup.ExternalID,
                Name = x.Backup.Name,
                Description = x.Backup.Description,
                IsTemporary = x.Backup.IsTemporary,
                IsUnencryptedOrPassphraseStored = x.IsUnencryptedOrPassphraseStored,
                Metadata = x.Backup.Metadata,
                Sources = x.Backup.Sources,
                Settings = x.Backup.Settings?.Select(y => new Dto.SettingDto()
                {
                    Name = y.Name,
                    Value = y.Value,
                    Filter = y.Filter,
                    Argument = y.Argument
                }),
                Filters = x.Backup.Filters?.Select(y => new Dto.FilterDto()
                {
                    Order = y.Order,
                    Include = y.Include,
                    Expression = y.Expression,
                }),
                TargetURL = x.Backup.TargetURL,
                ConnectionStringID = x.Backup.ConnectionStringID,
                OperationType = x.Backup.OperationType,
                Enabled = x.Backup.Enabled,
                RunAfterBackupID = x.Backup.RunAfterBackupID,
                RunAfterCondition = x.Backup.RunAfterCondition,
                DBPath = x.Backup.DBPath,
                DBPathExists = File.Exists(x.Backup.DBPath),
                Tags = x.Backup.Tags,
                AdditionalTargetURLs = x.Backup.AdditionalTargetURLs?.Select(t => new Dto.TargetUrlDto
                {
                    UrlKey = t.TargetUrlKey,
                    TargetUrl = t.TargetUrl,
                    Mode = t.Mode,
                    Interval = t.Interval,
                    ConnectionStringID = t.ConnectionStringID,
                    Options = t.Options
                }).ToArray() ?? Array.Empty<Dto.TargetUrlDto>()
            },
            Schedule = x.Schedule == null ? null : new Dto.ScheduleDto()
            {
                ID = x.Schedule.ID,
                Tags = x.Schedule.Tags,
                Time = x.Schedule.Time,
                Repeat = x.Schedule.Repeat,
                LastRun = x.Schedule.LastRun,
                Rule = x.Schedule.Rule,
                AllowedDays = x.Schedule.AllowedDays
            }
        });

        // Use DB setting if not set
        if (string.IsNullOrWhiteSpace(orderBy))
            orderBy = connection.ApplicationSettings.BackupListSortOrder;

        // Apply sorting, if any
        if (!string.IsNullOrWhiteSpace(orderBy))
            foreach (var direction in orderBy.Split(","))
                res = ApplySorting(res, direction);

        return res;
    }
}