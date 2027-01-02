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
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;

namespace Duplicati.Server.Database
{
    public class Backup : IBackup
    {
        public Backup()
        {
            this.ID = null;
        }

        internal void LoadChildren(Connection con)
        {
            if (this.IsTemporary)
            {
                this.Sources = new string[0];
                this.Settings = new ISetting[0];
                this.Filters = new IFilter[0];
                this.Metadata = new Dictionary<string, string>();
            }
            else
            {
                var id = long.Parse(this.ID!); // A stored backup has an ID
                this.Sources = con.GetSources(id);
                this.Settings = con.GetSettings(id);
                this.Filters = con.GetFilters(id);
                this.Metadata = con.GetMetadata(id);
                this.AdditionalTargetURLs = con.GetBackupTargetUrls(id);
            }
        }

        public void SetDBPath(string? path) => this.DBPath = path;

        /// <summary>
        /// The backup ID
        /// </summary>
        public string? ID { get; set; }
        /// <summary>
        /// The external ID for tracking the backup, or null if not set
        /// </summary>
        public string? ExternalID { get; set; }
        /// <summary>
        /// The backup name
        /// </summary>
        public string Name { get; set; } = null!; // Set by the database reader or the deserializer
        /// <summary>
        /// The backup description, or null if a posted or imported configuration has none;
        /// it is stored as an empty text
        /// </summary>
        public string? Description { get; set; }
        /// <summary>
        /// The backup tags
        /// </summary>
        public string[]? Tags { get; set; }
        /// <summary>
        /// The backup target url
        /// </summary>
        public string TargetURL { get; set; } = null!; // Set by the database reader or the deserializer
        /// <summary>
        /// The path to the local database
        /// </summary>
        // Without the attributes, the setter is not used when an exported configuration is read
        [Newtonsoft.Json.JsonProperty]
        [System.Text.Json.Serialization.JsonInclude]
        public string? DBPath { get; internal set; }

        /// <summary>
        /// The connection string ID, or -1 if not used
        /// </summary>
        public long ConnectionStringID { get; set; } = -1;

        /// <summary>
        /// The operation this backup performs when it runs.
        /// </summary>
        public OperationType OperationType { get; set; } = OperationType.Backup;

        /// <summary>
        /// Gets or sets a value indicating whether the scheduler runs this backup.
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// The ID of the backup this backup runs after, or <c>null</c> if it does not follow another backup.
        /// </summary>
        public string? RunAfterBackupID { get; set; }

        /// <summary>
        /// The outcome the run of <see cref="RunAfterBackupID"/> must have for this backup to be queued.
        /// </summary>
        public RunAfterCondition RunAfterCondition { get; set; } = RunAfterCondition.Success;

        /// <summary>
        /// The backup source folders and files
        /// </summary>
        public string[]? Sources { get; set; }

        /// <summary>
        /// The backup settings
        /// </summary>
        public ISetting[] Settings { get; set; } = null!; // Set by the database reader or the deserializer

        /// <summary>
        /// The filters applied to the source files
        /// </summary>
        public IFilter[] Filters { get; set; } = null!; // Set by the database reader or the deserializer

        /// <summary>
        /// The backup metadata
        /// </summary>
        public IDictionary<string, string>? Metadata { get; set; }

        /// <summary>
        /// Additional target URLs for remote synchronization
        /// These are used by RemoteSynchronizationModule and are separate from the primary TargetURL
        /// </summary>
        public IEnumerable<ITargetUrlEntry> AdditionalTargetURLs { get; set; } = new List<ITargetUrlEntry>();

        /// <summary>
        /// Gets a value indicating if this instance is not persisted to the database
        /// </summary>        
        public bool IsTemporary { get { return ID != null && ID.IndexOf("-", StringComparison.Ordinal) > 0; } }

        /// <summary>
        /// Sanitizes the backup TargetUrl from any fields in the PasswordFieldNames list.
        /// </summary>
        private void SanitizeTargetUrl()
        {
            // The rest of the URL is kept as it is written, as the encoded values are what the
            // decode_uri function in AppUtils.js expects
            this.TargetURL = QuerystringMasking.Remove(this.TargetURL, Connection.PasswordFieldNames);
        }

        /// <summary>
        /// Sanitizes the settings from any fields in the PasswordFieldNames list,
        /// and from the secrets in a setting that holds a URL to report to.
        /// </summary>
        private void SanitizeSettings()
        {
            this.Settings = this.Settings.Where((setting) => !Connection.PasswordFieldNames.Contains(setting.Name)).ToArray();
            foreach (var setting in this.Settings)
                setting.Value = QuerystringMasking.RemoveFromUrlOption(setting.Name, setting.Value, Connection.PasswordFieldNames) ?? "";
        }

        /// <summary>
        /// Sanitizes the sources from any fields in the PasswordFieldNames list.
        /// </summary>
        private void SanitizeSources()
        {
            if (this.Sources == null)
                return;

            for (int i = 0; i < this.Sources.Length; i++)
            {
                if (SourceMasking.IsSpecialSource(this.Sources[i]))
                {
                    var urlString = SourceMasking.ExtractUrl(this.Sources[i]);
                    var sanitized = QuerystringMasking.Remove(urlString, Connection.PasswordFieldNames);
                    if (sanitized != urlString)
                        this.Sources[i] = SourceMasking.ReplaceUrl(this.Sources[i], sanitized);
                }
            }
        }

        /// <inheritdoc/>
        public void RemoveSensitiveInformation()
        {
            SanitizeTargetUrl();
            SanitizeSettings();
            SanitizeSources();
            SanitizeAdditionalTargetUrls();
        }

        /// <summary>
        /// Sanitizes the additional target URLs from any fields in the PasswordFieldNames list.
        /// </summary>
        private void SanitizeAdditionalTargetUrls()
        {
            if (AdditionalTargetURLs == null)
                return;

            foreach (var target in AdditionalTargetURLs)
            {
                if (target == null)
                    continue;

                // The options are sanitized for a destination without a URL as well
                if (!string.IsNullOrEmpty(target.TargetUrl))
                    target.TargetUrl = QuerystringMasking.Remove(target.TargetUrl, Connection.PasswordFieldNames);
                target.Options = RemoveTargetOptionSecrets(target.Options, Connection.PasswordFieldNames);
            }
        }

        /// <summary>
        /// Reads the value of an option of a secondary destination as text
        /// </summary>
        /// <param name="value">The value, which is a string or the JSON it was read from</param>
        /// <returns>The text, or null if the value is not a string</returns>
        private static string? TargetOptionText(object? value)
            => value switch
            {
                string text => text,
                System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } element => element.GetString(),
                _ => null
            };

        /// <summary>
        /// Checks if an option of a secondary destination holds the password placeholder
        /// </summary>
        /// <param name="target">The secondary destination</param>
        /// <returns><c>true</c> if an option holds the placeholder; otherwise <c>false</c></returns>
        internal static bool HasMaskedTargetOption(ITargetUrlEntry target)
            => target?.Options != null && target.Options.Values.Any(x =>
                Connection.IsPasswordPlaceholder(TargetOptionText(x))
                || (TargetOptionList(x)?.OfType<string>().Any(IsMaskedTargetOptionEntry) ?? false));

        /// <summary>
        /// Reads the value of an option of a secondary destination as a list, which is what
        /// the options that carry further options are, such as <c>dst-options</c>
        /// </summary>
        /// <param name="value">The value, which is a list or the JSON it was read from</param>
        /// <returns>The items with the texts as strings, or null if the value is not a list</returns>
        private static List<object>? TargetOptionList(object? value)
            => value switch
            {
                string => null,
                System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Array } element
                    => element.EnumerateArray().Select(x => TargetOptionText(x) ?? (object)x).ToList(),
                System.Text.Json.JsonElement => null,
                System.Collections.IDictionary => null,
                System.Collections.IEnumerable items => items.Cast<object>().Select(x => TargetOptionText(x) ?? x).ToList(),
                _ => null
            };

        /// <summary>
        /// Splits an entry of an option list, written as <c>--name=value</c>, at its name
        /// </summary>
        /// <param name="entry">The entry</param>
        /// <returns>The name as it is written, and the index of the separator or -1 if the entry has no value</returns>
        private static (string Name, int Separator) SplitTargetOptionEntry(string entry)
        {
            var ix = entry.IndexOf('=');
            return ((ix < 0 ? entry : entry[..ix]).Trim(), ix);
        }

        /// <summary>
        /// Checks if an entry of an option list holds the password placeholder as its value
        /// </summary>
        /// <param name="entry">The entry</param>
        /// <returns><c>true</c> if the value is the placeholder; otherwise <c>false</c></returns>
        private static bool IsMaskedTargetOptionEntry(string entry)
        {
            var (_, ix) = SplitTargetOptionEntry(entry);
            return ix >= 0 && Connection.IsPasswordPlaceholder(entry[(ix + 1)..]);
        }

        /// <summary>
        /// Rewrites the entries of an option of a secondary destination that is a list
        /// </summary>
        /// <param name="value">The value of the option</param>
        /// <param name="map">Gives the new entry for an entry, or null to leave the entry out</param>
        /// <returns>The new list, or the value itself if it is not a list or no entry changed</returns>
        private static object MapTargetOptionList(object value, Func<string, string?> map)
        {
            var items = TargetOptionList(value);
            if (items == null)
                return value;

            var changed = false;
            var result = new List<object>();
            foreach (var item in items)
            {
                if (item is not string entry)
                {
                    result.Add(item);
                    continue;
                }

                var mapped = map(entry);
                changed |= mapped != entry;
                if (mapped != null)
                    result.Add(mapped);
            }

            return changed ? result : value;
        }

        /// <summary>
        /// Removes the options of a secondary destination that hold a secret, and the entries
        /// that hold a secret from the options that are a list of further options
        /// </summary>
        /// <param name="options">The options of the destination</param>
        /// <param name="protectedNames">The names of the options that hold a secret</param>
        /// <returns>The options without the secrets</returns>
        private static Dictionary<string, object>? RemoveTargetOptionSecrets(Dictionary<string, object>? options, IReadOnlySet<string> protectedNames)
            => options?
                .Where(x => !protectedNames.Contains(x.Key))
                .ToDictionary(
                    x => x.Key,
                    x => MapTargetOptionList(x.Value, entry => protectedNames.Contains(SplitTargetOptionEntry(entry).Name) ? null : entry),
                    options.Comparer);

        /// <summary>
        /// Replaces the value of an entry of an option list with the password placeholder, if the entry holds a secret
        /// </summary>
        /// <param name="entry">The entry</param>
        /// <param name="protectedNames">The names of the options that hold a secret</param>
        /// <returns>The entry without the secret</returns>
        private static string MaskTargetOptionEntry(string entry, IReadOnlySet<string> protectedNames)
        {
            var (name, ix) = SplitTargetOptionEntry(entry);
            return ix < 0 || ix == entry.Length - 1 || !protectedNames.Contains(name)
                ? entry
                : entry[..(ix + 1)] + Connection.PASSWORD_PLACEHOLDER;
        }

        /// <summary>
        /// The name of an entry of an option list as it is compared, which is without the leading dashes
        /// </summary>
        /// <param name="entry">The entry</param>
        /// <returns>The name</returns>
        private static string TargetOptionEntryKey(string entry)
        {
            var name = SplitTargetOptionEntry(entry).Name;
            return name.StartsWith("--", StringComparison.Ordinal) ? name[2..] : name;
        }

        /// <summary>
        /// Puts the stored secret back in an entry of an option list that holds the password placeholder
        /// </summary>
        /// <param name="entry">The entry</param>
        /// <param name="optionName">The name of the option the list is the value of</param>
        /// <param name="previous">The stored value of the option, if there is one</param>
        /// <param name="targetUrlKey">The key of the destination, for the error message</param>
        /// <returns>The entry with the stored secret</returns>
        private static string UnmaskTargetOptionEntry(string entry, string optionName, object? previous, string targetUrlKey)
        {
            if (!IsMaskedTargetOptionEntry(entry))
                return entry;

            // As when the options are read, the last entry with a name is the one that counts
            var key = TargetOptionEntryKey(entry);
            return TargetOptionList(previous)?.OfType<string>()
                .LastOrDefault(x => string.Equals(TargetOptionEntryKey(x), key, StringComparison.OrdinalIgnoreCase) && !IsMaskedTargetOptionEntry(x))
                ?? throw new InvalidOperationException($"Cannot unmask entry '{key}' of option '{optionName}' of the target URL with key '{targetUrlKey}' because it did not exist in the previous configuration.");
        }

        /// <summary>
        /// Replaces the options of a secondary destination that hold a secret with the password placeholder
        /// </summary>
        /// <param name="options">The options of the destination</param>
        /// <param name="protectedNames">The names of the options that hold a secret</param>
        /// <returns>The options without the secrets</returns>
        private static Dictionary<string, object>? MaskTargetOptions(Dictionary<string, object>? options, IReadOnlySet<string> protectedNames)
            => options?.ToDictionary(
                x => x.Key,
                x => protectedNames.Contains(x.Key)
                    ? Connection.PASSWORD_PLACEHOLDER
                    : MapTargetOptionList(x.Value, entry => MaskTargetOptionEntry(entry, protectedNames)),
                options.Comparer);

        /// <summary>
        /// Checks if an option of a secondary destination, or an entry of an option list, holds the password
        /// placeholder for a secret that the backend sends to its server
        /// </summary>
        /// <param name="target">The secondary destination</param>
        /// <returns><c>true</c> if such an option holds the placeholder; otherwise <c>false</c></returns>
        private static bool HasMaskedTargetCredential(ITargetUrlEntry target)
            => target.Options != null && target.Options.Any(x =>
                (Connection.BackendPasswordFieldNames.Contains(x.Key) && Connection.IsPasswordPlaceholder(TargetOptionText(x.Value)))
                || (TargetOptionList(x.Value)?.OfType<string>().Any(entry => IsMaskedTargetOptionEntry(entry) && Connection.BackendPasswordFieldNames.Contains(SplitTargetOptionEntry(entry).Name)) ?? false));

        /// <summary>
        /// Gets the options of a secondary destination that select the server, among the options and the entries of the option lists
        /// </summary>
        /// <param name="target">The secondary destination</param>
        /// <returns>The options in an order that does not depend on where they are</returns>
        private static List<string> TargetDestinationOptions(ITargetUrlEntry target)
        {
            var result = new List<string>();
            foreach (var option in target.Options ?? [])
            {
                if (QuerystringMasking.IsDestinationOption(option.Key, target.TargetUrl))
                    result.Add(option.Key.TrimStart('-').ToLowerInvariant() + "=" + TargetOptionText(option.Value));

                foreach (var entry in TargetOptionList(option.Value)?.OfType<string>() ?? [])
                {
                    var (_, ix) = SplitTargetOptionEntry(entry);
                    if (QuerystringMasking.IsDestinationOption(TargetOptionEntryKey(entry), target.TargetUrl))
                        result.Add(option.Key.ToLowerInvariant() + ":" + TargetOptionEntryKey(entry).ToLowerInvariant() + "=" + (ix < 0 ? "" : entry[(ix + 1)..].Trim()));
                }
            }

            result.Sort(StringComparer.Ordinal);
            return result;
        }

        /// <summary>
        /// Gets the settings of a backup that select the server of the destination
        /// </summary>
        /// <param name="settings">The settings of the backup</param>
        /// <param name="url">The URL of the destination of the backup</param>
        /// <returns>The settings in an order that does not depend on where they are</returns>
        private static List<string> DestinationSettings(IEnumerable<ISetting>? settings, string? url)
            => (settings ?? [])
                .Where(x => x != null && QuerystringMasking.IsDestinationOption(x.Name, url))
                .Select(x => x.Name.TrimStart('-').ToLowerInvariant() + "=" + x.Value)
                .Order(StringComparer.Ordinal)
                .ToList();

        /// <summary>
        /// Refuses to restore masked credentials that are not in the URL when the destination is not the one
        /// they were saved for. The masked values in a URL are checked when the URL is unmasked, but a secret
        /// can also be a setting of the backup or an option of a secondary destination, and the server can
        /// be chosen by such a setting or option as well. Without this check a caller who only sees the masked
        /// values could change the server and have the stored credentials sent to it.
        /// </summary>
        /// <param name="url">The new URL of the destination</param>
        /// <param name="previousUrls">The stored URLs the destination can have had</param>
        /// <param name="destinationOptionsChanged">Whether a setting or an option that selects the server was changed</param>
        /// <exception cref="Library.Interface.UserInformationException">The destination was changed</exception>
        private static void RequireSameDestination(string? url, IEnumerable<string?> previousUrls, bool destinationOptionsChanged)
        {
            if (destinationOptionsChanged)
                throw QuerystringMasking.DestinationChanged();

            // An empty URL is left for the validation to report
            var stored = previousUrls.OfType<string>().Where(x => x.Length > 0).ToList();
            if (!string.IsNullOrEmpty(url) && stored.Count > 0 && !stored.Any(x => QuerystringMasking.IsSameDestination(url, x)))
                throw QuerystringMasking.DestinationChanged();
        }

        /// <summary>
        /// Puts the stored secrets back in the options of a secondary destination that hold the password placeholder
        /// </summary>
        /// <param name="target">The secondary destination</param>
        /// <param name="previous">The stored destination with the same key, if there is one</param>
        private static void UnmaskTargetOptions(ITargetUrlEntry target, ITargetUrlEntry? previous)
        {
            if (target.Options == null || !HasMaskedTargetOption(target))
                return;

            var prevOptions = new Dictionary<string, object>(previous?.Options ?? [], StringComparer.OrdinalIgnoreCase);
            target.Options = target.Options.ToDictionary(
                x => x.Key,
                x => !Connection.IsPasswordPlaceholder(TargetOptionText(x.Value))
                    ? MapTargetOptionList(x.Value, entry => UnmaskTargetOptionEntry(entry, x.Key, prevOptions.GetValueOrDefault(x.Key), target.TargetUrlKey))
                    : prevOptions.TryGetValue(x.Key, out var prevValue)
                        ? prevValue
                        : throw new InvalidOperationException($"Cannot unmask option '{x.Key}' of the target URL with key '{target.TargetUrlKey}' because it did not exist in the previous configuration."),
                target.Options.Comparer);
        }

        /// <inheritdoc/>
        public void MaskSensitiveInformation()
        {
            var protectedNames = Connection.PasswordFieldNames;
            TargetURL = QuerystringMasking.Mask(TargetURL, protectedNames);
            Sources = SourceMasking.MaskSources(Sources, protectedNames);

            // Mask additional target URLs
            if (AdditionalTargetURLs != null)
                foreach (var target in AdditionalTargetURLs)
                    if (target != null)
                    {
                        target.TargetUrl = QuerystringMasking.Mask(target.TargetUrl, protectedNames);
                        target.Options = MaskTargetOptions(target.Options, protectedNames);
                    }

            if (Settings != null)
                foreach (var setting in Settings)
                    if (protectedNames.Contains(setting.Name))
                        setting.Value = Connection.PASSWORD_PLACEHOLDER;
        }

        /// <inheritdoc/>
        public void UnmaskSensitiveInformation(IBackup previous, IReadOnlyDictionary<long, string> connectionStrings)
        {
            if (previous == null)
                throw new ArgumentNullException(nameof(previous));

            // If there is a connection string ID, and it is different from the previous one,
            // the user has changed the connection strings source
            var constrChanged = ConnectionStringID > 0 && ConnectionStringID != previous.ConnectionStringID;
            var constr = constrChanged
                ? connectionStrings.GetValueOrDefault(previous.ConnectionStringID)
                : previous.TargetURL;

            // The values are only copied from a URL with the same destination as the new URL,
            // so the connection string that the user changed to is the first place to look
            var newConstr = constrChanged ? connectionStrings.GetValueOrDefault(ConnectionStringID) : null;

            // The server can also be chosen by a setting, so a masked value is not restored when such a setting was changed
            string?[] previousUrls = [newConstr, constr, previous.TargetURL];
            var destinationSettingsChanged = !DestinationSettings(Settings, TargetURL).SequenceEqual(DestinationSettings(previous.Settings, previous.TargetURL), StringComparer.Ordinal);

            // An empty target is left for the validation to report, rather than failing here
            if (!string.IsNullOrEmpty(TargetURL))
            {
                if (destinationSettingsChanged && Connection.UrlContainsPasswordPlaceholder(TargetURL))
                    throw QuerystringMasking.DestinationChanged();

                TargetURL = QuerystringMasking.Unmask(TargetURL, previousUrls);
            }
            Sources = SourceMasking.UnmaskSources(Sources, previous.Sources);

            // Unmask additional target URLs
            var prevAdditionalTargets = previous.AdditionalTargetURLs?.ToList();
            if (AdditionalTargetURLs != null && prevAdditionalTargets != null)
            {
                var prevTargets = prevAdditionalTargets.ToDictionary(
                    x => x.TargetUrlKey,
                    x => x,
                    StringComparer.OrdinalIgnoreCase);

                foreach (var target in AdditionalTargetURLs)
                {
                    if (target == null)
                        continue;

                    // The stored URLs that the masked values of the destination can come from
                    var prevValue = prevTargets.GetValueOrDefault(target.TargetUrlKey);
                    string?[] prevTargetUrls;
                    if (prevValue != null)
                    {
                        var targetConstrChanged = target.ConnectionStringID > 0 && target.ConnectionStringID != prevValue.ConnectionStringID;
                        var prevTarget = targetConstrChanged
                            ? connectionStrings.GetValueOrDefault(prevValue.ConnectionStringID)
                            : prevValue.TargetUrl;
                        var newTarget = targetConstrChanged ? connectionStrings.GetValueOrDefault(target.ConnectionStringID) : null;
                        prevTargetUrls = [newTarget, prevTarget, prevValue.TargetUrl];
                    }
                    else
                    {
                        prevTargetUrls = [target.ConnectionStringID > 0 ? connectionStrings.GetValueOrDefault(target.ConnectionStringID) : null];
                    }

                    // The credentials in the options are only restored for the server they were saved for, as the ones in the URL
                    var hasMaskedUrl = Connection.UrlContainsPasswordPlaceholder(target.TargetUrl);
                    if (prevValue != null && (hasMaskedUrl || HasMaskedTargetCredential(target)))
                        RequireSameDestination(target.TargetUrl, prevTargetUrls, !TargetDestinationOptions(target).SequenceEqual(TargetDestinationOptions(prevValue), StringComparer.Ordinal));

                    UnmaskTargetOptions(target, prevValue);

                    if (hasMaskedUrl)
                    {
                        if (prevValue == null && target.ConnectionStringID <= 0)
                            throw new InvalidOperationException($"Cannot unmask target URL with key '{target.TargetUrlKey}' because it did not exist in the previous configuration.");

                        target.TargetUrl = QuerystringMasking.Unmask(target.TargetUrl, prevTargetUrls);
                    }
                }
            }

            var prevSettings = previous.Settings.ToDictionary(x => x.Name, x => x.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var setting in this.Settings)
            {
                if (Connection.IsPasswordPlaceholder(setting.Value))
                {
                    // A credential of the backend is only restored for the server it was saved for
                    if (Connection.BackendPasswordFieldNames.Contains(setting.Name))
                        RequireSameDestination(TargetURL, previousUrls, destinationSettingsChanged);

                    if (prevSettings.TryGetValue(setting.Name, out var prevValue))
                        setting.Value = prevValue;
                    else
                        throw new InvalidOperationException($"Cannot unmask setting '{setting.Name}' because it did not exist in the previous configuration.");
                }
            }
        }

        public Backup Clone()
        {
            return new Backup()
            {
                ID = this.ID,
                ExternalID = this.ExternalID,
                Name = this.Name,
                Description = this.Description,
                Tags = (string[]?)this.Tags?.Clone() ?? [],
                TargetURL = this.TargetURL,
                ConnectionStringID = this.ConnectionStringID,
                OperationType = this.OperationType,
                Enabled = this.Enabled,
                RunAfterBackupID = this.RunAfterBackupID,
                RunAfterCondition = this.RunAfterCondition,
                DBPath = this.DBPath,
                Sources = (string[]?)this.Sources?.Clone() ?? [],
                Settings = this.Settings?.Select(s => new Setting { Name = s.Name, Value = s.Value, Filter = s.Filter }).ToArray() ?? [],
                Filters = this.Filters?.Select(f => new Filter { Order = f.Order, Include = f.Include, Expression = f.Expression }).ToArray() ?? [],
                Metadata = this.Metadata == null ? null : new Dictionary<string, string>(this.Metadata),
                AdditionalTargetURLs = this.AdditionalTargetURLs?.Select(t => new TargetUrlEntry
                {
                    ID = t.ID,
                    BackupID = t.BackupID,
                    TargetUrlKey = t.TargetUrlKey,
                    TargetUrl = t.TargetUrl,
                    ConnectionStringID = t.ConnectionStringID,
                    Mode = t.Mode,
                    Interval = t.Interval,
                    Options = t.Options == null ? null : new Dictionary<string, object>(t.Options, t.Options.Comparer),
                    CreatedAt = t.CreatedAt,
                    UpdatedAt = t.UpdatedAt
                }).Cast<ITargetUrlEntry>().ToList() ?? new List<ITargetUrlEntry>()
            };
        }
    }
}

