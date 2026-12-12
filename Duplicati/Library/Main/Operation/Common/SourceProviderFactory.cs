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
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Snapshots;
using Duplicati.Library.SourceProvider;
using Duplicati.Library.Utility;

#nullable enable

namespace Duplicati.Library.Main.Operation.Common
{
    /// <summary>
    /// A remote source given on the form "@mountpoint|url", split into its parts
    /// </summary>
    /// <param name="Mountpoint">The mountpoint where the remote source is logically mounted</param>
    /// <param name="Url">The url of the remote source</param>
    public sealed record RemoteSource(string Mountpoint, string Url);

    /// <summary>
    /// Factory for creating source providers from a list of source paths.
    /// This logic is shared between backup and sync operations to ensure
    /// consistent source enumeration behavior.
    /// </summary>
    public static class SourceProviderFactory
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Log.LogTagFromType(typeof(SourceProviderFactory));

        /// <summary>
        /// The option that enables storing metadata content in the database
        /// </summary>
        public const string StoreMetadataContentInDatabaseOption = "store-metadata-content-in-database";

        /// <summary>
        /// Normalizes a mount point to the form the source providers are mounted at: a full
        /// path ending with the directory separator, so the same mount point written in
        /// different ways is the same path
        /// </summary>
        /// <param name="mountpoint">The mount point as given in the source</param>
        /// <returns>The normalized mount point</returns>
        public static string NormalizeMountpoint(string mountpoint)
            => Path.GetFullPath(Duplicati.Library.Common.IO.Util.AppendDirSeparator(mountpoint));

        /// <summary>
        /// Splits a remote source on the form "@mountpoint|url" into its parts
        /// </summary>
        /// <param name="source">The source to split</param>
        /// <returns>The remote source, or null if the source is not a remote source</returns>
        public static RemoteSource? ParseRemoteSource(string? source)
        {
            if (string.IsNullOrWhiteSpace(source))
                return null;

            // Remote sources are given on the form "@mountpoint|url"
            var match = Regex.Match(source, @"^@(?<mountpoint>[^|]+)\|(?<url>.+)$", RegexOptions.IgnoreCase);
            return match.Success
                ? new RemoteSource(match.Groups["mountpoint"].Value, match.Groups["url"].Value)
                : null;
        }

        /// <summary>
        /// Translates the filter entries that are written with the prefix of a prefix-based
        /// source provider (e.g. <c>-%MSSQL%\server\instance\database</c>) to the virtual
        /// paths the provider stores its entries under, so a filter can use the same syntax
        /// as the sources. Wildcard entries get the prefix replaced, literal entries are
        /// translated by the provider, and regular expressions and filter groups are kept as-is.
        /// </summary>
        /// <param name="filter">The filter to translate</param>
        /// <returns>The translated filter, or the same instance if nothing was translated</returns>
        public static IFilter? TranslatePrefixedFilters(IFilter? filter)
        {
            if (filter == null || filter.Empty)
                return filter;

            var entries = FilterExpression.Serialize(filter);
            var translated = entries.Select(TranslatePrefixedFilterEntry).ToArray();

            return entries.SequenceEqual(translated, StringComparer.Ordinal)
                ? filter
                : FilterExpression.Deserialize(translated);
        }

        /// <summary>
        /// A filter entry that starts with <c>?:</c> names a path at the root of any drive, such as the
        /// <c>?:\$Recycle.Bin\</c> of the default excludes (the filter groups are expanded into their
        /// entries when the filter is made). A remote source is mounted below a folder instead of on a
        /// drive, so these entries did not reach the root of the share. For each remote source, this adds
        /// each such entry again with the mount point in place of the drive, right after the entry and with
        /// its sign, so the filter keeps its order.
        /// </summary>
        /// <param name="filter">The filter to extend</param>
        /// <param name="sources">The sources of the operation</param>
        /// <returns>The extended filter, or the same instance if nothing was added</returns>
        public static IFilter? AddDriveRootEntriesForRemoteSources(IFilter? filter, IEnumerable<string> sources)
        {
            if (filter == null || filter.Empty)
                return filter;

            // A mount point that is not a valid rooted path is reported when the source is loaded,
            // and one with a wildcard character would make the added entries match more than the share
            var mountpoints = sources
                .Select(ParseRemoteSource)
                .OfType<RemoteSource>()
                .Select(x => x.Mountpoint)
                .Where(x => Path.IsPathRooted(x) && !x.Any(c => c == '*' || c == '?' || Path.GetInvalidPathChars().Contains(c)))
                .Select(x => NormalizeMountpoint(x).TrimEnd(Path.DirectorySeparatorChar))
                .Distinct(Library.Utility.Utility.ClientFilenameStringComparer)
                .ToList();
            if (mountpoints.Count == 0)
                return filter;

            var entries = FilterExpression.Serialize(filter);
            var result = new List<string>(entries.Length);
            var added = false;
            foreach (var entry in entries)
            {
                result.Add(entry);

                // The entry is the sign followed by the expression; "?:" followed by a separator is a drive root
                if (entry.Length < 4 || entry[1] != '?' || entry[2] != ':' || (entry[3] != '\\' && entry[3] != '/'))
                    continue;

                var rest = entry.Substring(3);
                foreach (var mountpoint in mountpoints)
                {
                    result.Add(entry[0] + mountpoint + rest);
                    added = true;
                }
            }

            return added ? FilterExpression.Deserialize(result.ToArray()) : filter;
        }

        /// <summary>
        /// Translates a single serialized filter entry, see <see cref="TranslatePrefixedFilters"/>
        /// </summary>
        /// <param name="entry">The serialized entry, starting with <c>+</c> or <c>-</c></param>
        /// <returns>The translated entry</returns>
        private static string TranslatePrefixedFilterEntry(string entry)
        {
            if (entry.Length < 2)
                return entry;

            var sign = entry.Substring(0, 1);
            var literal = entry[1] == '@';
            var expression = literal ? entry.Substring(2) : entry.Substring(1);

            var module = SourceProviders.SourceProviderModules.BuiltInPrefixSourceProviderModules
                .FirstOrDefault(x => x.MatchesSource(expression));
            if (module == null)
                return entry;

            var isWildcard = !literal && (expression.Contains('*') || expression.Contains('?'));
            if (isWildcard)
            {
                // The source syntax uses a backslash on every platform
                var rest = expression.Substring(module.SourcePrefix.Length).Replace('\\', Path.DirectorySeparatorChar);
                return sign + module.MountedPath.TrimEnd(Path.DirectorySeparatorChar) + rest;
            }

            var path = module.TranslateSourcePath(expression);
            if (path == null)
            {
                Log.WriteWarningMessage(LOGTAG, "PrefixedFilterNotTranslated", null, "The filter \"{0}\" does not name an item of the source provider \"{1}\" and will not match anything", entry, module.Key);
                return entry;
            }

            return sign + "@" + path;
        }

        /// <summary>
        /// Enables the "store-metadata-content-in-database" option if any of the sources
        /// is provided by a source provider that requires it, and the option is not already set
        /// </summary>
        /// <param name="sources">The sources to check</param>
        /// <param name="options">The options to update</param>
        /// <param name="log">True to log that the option was enabled, which is for when an operation is about to run; false when the options are only being looked up</param>
        /// <returns>True if the option was enabled; false otherwise</returns>
        public static bool EnableMetadataStorageIfRequiredBySources(IEnumerable<string>? sources, IDictionary<string, string?> options, bool log)
        {
            if (sources == null || options.ContainsKey(StoreMetadataContentInDatabaseOption))
                return false;

            var provider = FindSourceProviderWith(sources, x => x.NeedsStoredMetadata);
            if (provider == null)
                return false;

            if (log)
                Log.WriteInformationMessage(LOGTAG, "AutoEnableMetadataStorage", "The source provider \"{0}\" requires metadata to be stored in the database, automatically enabling the option --{1}", provider, StoreMetadataContentInDatabaseOption);
            options[StoreMetadataContentInDatabaseOption] = "true";
            return true;
        }

        /// <summary>
        /// Sets the "filter-case-sensitivity" option to case-sensitive if any of the sources
        /// is provided by a source provider that names its items with case-sensitive paths,
        /// and the option is not already set
        /// </summary>
        /// <param name="sources">The sources to check</param>
        /// <param name="options">The options to update</param>
        /// <param name="log">True to log that the option was set, which is for when an operation is about to run; false when the options are only being looked up</param>
        /// <returns>True if the option was set; false otherwise</returns>
        public static bool EnableCaseSensitiveFiltersIfRequiredBySources(IEnumerable<string>? sources, IDictionary<string, string?> options, bool log)
        {
            if (sources == null || options.ContainsKey(Options.FILTER_CASE_SENSITIVITY_OPTION))
                return false;

            var provider = FindSourceProviderWith(sources, x => x.NeedsCaseSensitiveFilters);
            if (provider == null)
                return false;

            var value = nameof(Options.FilterCaseSensitivityMode.Sensitive).ToLowerInvariant();
            if (log)
                Log.WriteInformationMessage(LOGTAG, "AutoEnableCaseSensitiveFilters", "The source provider \"{0}\" names its items with case-sensitive paths, automatically setting the option --{1}={2}", provider, Options.FILTER_CASE_SENSITIVITY_OPTION, value);
            options[Options.FILTER_CASE_SENSITIVITY_OPTION] = value;
            return true;
        }

        /// <summary>
        /// Finds the first source provider that serves one of the sources and matches the predicate
        /// </summary>
        /// <param name="sources">The sources to check</param>
        /// <param name="predicate">The predicate the source provider must match</param>
        /// <returns>The key of the matching source provider, or <c>null</c> if no source uses one</returns>
        private static string? FindSourceProviderWith(IEnumerable<string> sources, Func<ISourceProvider, bool> predicate)
        {
            var sourcesList = sources as IReadOnlyList<string> ?? sources.ToList();

            // Check if any prefix-based source providers that match the predicate serve the sources.
            // A provider that is not supported on this platform will not serve the source
            var prefixProvider = SourceProviders.SourceProviderModules.BuiltInPrefixSourceProviderModules
                .Where(x => predicate(x) && x.IsSupported)
                .FirstOrDefault(m => sourcesList.Any(m.MatchesSource));
            if (prefixProvider != null)
                return prefixProvider.Key;

            // Find the keys of the source providers that match the predicate
            var matchingProviders = SourceProviderLoader.Modules
                .Where(x => predicate(x))
                .Select(x => x.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (matchingProviders.Count == 0)
                return null;

            foreach (var source in sourcesList)
            {
                var remoteSource = ParseRemoteSource(source);
                if (remoteSource == null)
                    continue;

                string scheme;
                try
                {
                    scheme = new Duplicati.Library.Utility.RelaxedUri(remoteSource.Url).Scheme;
                }
                catch
                {
                    // Invalid source urls are reported when the source provider is loaded
                    continue;
                }

                if (matchingProviders.Contains(scheme))
                    return scheme;
            }

            return null;
        }

        /// <summary>
        /// Gets a single source provider for the given sources
        /// </summary>
        /// <param name="sources">The sources to get providers for</param>
        /// <param name="options">The options to use</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The combined source provider</returns>
        public static async Task<ISourceProvider> GetSourceProviderAsync(IEnumerable<string> sources, Options options, CancellationToken cancellationToken)
            => Combiner.Combine(await GetSourceProvidersAsync(sources, options, cancellationToken));

        /// <summary>
        /// Gets a snapshot service for the given sources
        /// </summary>
        /// <param name="sources">The sources to get the snapshot for, which are the entries the snapshot enumerates</param>
        /// <param name="extraSnapshotPaths">Paths that are not sources, but must be readable through the snapshot (e.g. the files a snapshot-aware provider reads)</param>
        /// <param name="options">The options to use</param>
        /// <returns>The snapshot service</returns>
        public static ISnapshotService GetFileSnapshotService(IEnumerable<string> sources, IEnumerable<string> extraSnapshotPaths, Options options)
        {
            try
            {
                if (options.SnapShotStrategy != Options.OptimizationStrategy.Off)
                    return SnapshotUtility.CreateSnapshot(sources, extraSnapshotPaths, options.RawOptions, options.SymlinkPolicy == Options.SymlinkStrategy.Follow);
            }
            catch (Exception ex)
            {
                var providerRequiresVCRedist = OperatingSystem.IsWindows()
                    ? WindowsSnapshot.VCREDIST_PROVIDERS.Contains(options.SnapShotProvider)
                    : false;

                var needsVisualCRedist = providerRequiresVCRedist
                    && !PermissionHelper.IsVisualCRedistInstalled();

                if (options.SnapShotStrategy == Options.OptimizationStrategy.Required)
                    throw new UserInformationException(Strings.Common.SnapshotFailedError(ex.Message, PermissionHelper.HasSnapshotPrivilege(), needsVisualCRedist), "SnapshotFailed", ex);
                else if (options.SnapShotStrategy == Options.OptimizationStrategy.On)
                    Log.WriteWarningMessage(LOGTAG, "SnapshotFailed", ex, Strings.Common.SnapshotFailedError(ex.Message, PermissionHelper.HasSnapshotPrivilege(), needsVisualCRedist));
                else if (options.SnapShotStrategy == Options.OptimizationStrategy.Auto)
                    Log.WriteInformationMessage(LOGTAG, "SnapshotFailed", Strings.Common.SnapshotFailedError(ex.Message, PermissionHelper.HasSnapshotPrivilege(), needsVisualCRedist));
            }

            var useSeBackup = false;
            if (options.BackupReadStrategy != Options.OptimizationStrategy.Off)
            {
                if (!OperatingSystem.IsWindows() || !PermissionHelper.HasSeBackupPrivilege())
                {
                    if (options.BackupReadStrategy == Options.OptimizationStrategy.Required)
                        throw new UserInformationException(Strings.Common.BackupReadNotAvailable, "BackupReadNotAvailable");
                    else if (options.BackupReadStrategy == Options.OptimizationStrategy.On)
                        Log.WriteWarningMessage(LOGTAG, "BackupReadNotAvailable", null, Strings.Common.BackupReadNotAvailable);
                    else
                        Log.WriteInformationMessage(LOGTAG, "BackupReadNotAvailable", Strings.Common.BackupReadNotAvailable);
                }
                else
                {
                    useSeBackup = true;
                }
            }

            return SnapshotUtility.CreateNoSnapshot(
                paths: sources,
                ignoreAdvisoryLocking: options.IgnoreAdvisoryLocking,
                followSymlinks: options.SymlinkPolicy == Options.SymlinkStrategy.Follow,
                useSeBackup: useSeBackup,
                enableAdsBackup: options.EnableAdsBackup,
                macOSPhotosHandling: options.HandleMacOSPhotoLibrary,
                photosLibraryPath: options.MacOSPhotoLibraryPath);
        }

        /// <summary>
        /// Checks if a source is a plain local path that is handled by the local file source
        /// </summary>
        /// <param name="source">The source to check</param>
        /// <returns>True if the source is a local file or folder</returns>
        public static bool IsLocalFileSource(string source)
        {
            if (string.IsNullOrWhiteSpace(source) || source.StartsWith("@"))
                return false;
            if (SourceProviders.SourceProviderModules.BuiltInPrefixSourceProviderModules.Any(m => m.MatchesSource(source)))
                return false;
            return "file".Equals(Duplicati.Library.Utility.Utility.GuessScheme(source) ?? "file", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Gets all source providers for the given sources
        /// </summary>
        /// <param name="sources">The sources to get providers for</param>
        /// <param name="options">The options to use</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The source providers</returns>
        public static async Task<List<ISourceProvider>> GetSourceProvidersAsync(IEnumerable<string> sources, Options options, CancellationToken cancellationToken)
        {
            // Split off the sources that are handled by prefix-based source providers
            var prefixProviderMatches = SourceProviders.SourceProviderModules.BuiltInPrefixSourceProviderModules
                .Select(m => (Module: m, Sources: sources.Where(m.MatchesSource).ToList()))
                .Where(x => x.Sources.Count > 0)
                .ToList();

            if (prefixProviderMatches.Count > 0)
            {
                var matchedSources = prefixProviderMatches.SelectMany(x => x.Sources).ToHashSet(StringComparer.OrdinalIgnoreCase);
                sources = sources.Where(x => !matchedSources.Contains(x)).ToList();
            }

            // Group the sources by their type, so we can combine all snapshot paths into a single snapshot
            var sourceTypes = sources.GroupBy(x => x.StartsWith("@") ? "@" : Duplicati.Library.Utility.Utility.GuessScheme(x) ?? "file", StringComparer.OrdinalIgnoreCase);

            // To avoid leaking snapshot instances, we create all instances first and then dispose them if an exception occurs
            // The number of instances is expected to be low, so the memory overhead is acceptable
            var results = new List<ISourceProvider>();
            var uninitializedProviders = new List<ISourceProviderModule>();
            var snapshotAwareProviders = new List<ISnapshotAwareModule>();

            // The snapshot shared by the file source and the snapshot-aware providers.
            // It is owned by the LocalFileSource when there is one, and otherwise by the
            // first snapshot-aware provider that initializes, so that it is released
            // when the providers are; until then this method owns it
            ISnapshotService? fileSnapshot = null;
            var snapshotOwned = false;
            var fileSources = new List<string>();

            try
            {
                foreach (var entry in sourceTypes)
                {
                    if ("file".Equals(entry.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        fileSources.AddRange(entry);
                    }
                    else if ("vss".Equals(entry.Key, StringComparison.OrdinalIgnoreCase) || "lvm".Equals(entry.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add(new LocalFileSource(SnapshotUtility.CreateSnapshot(entry, [], options.RawOptions, options.SymlinkPolicy == Options.SymlinkStrategy.Follow)));
                    }
                    else if ("@".Equals(entry.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var url in entry)
                        {
                            var sanitizedUrl = Duplicati.Library.Utility.Utility.GetUrlWithoutCredentials(url);
                            var remoteSource = ParseRemoteSource(url);
                            if (remoteSource != null)
                            {
                                var mountpoint = remoteSource.Mountpoint;

                                if (mountpoint.Any(x => Path.GetInvalidPathChars().Contains(x)))
                                    throw new UserInformationException(string.Format("The mountpoint \"{0}\" contains invalid characters", mountpoint), "InvalidMountpoint");
                                if (!Path.IsPathRooted(mountpoint))
                                    throw new UserInformationException(string.Format("The mountpoint \"{0}\" is not a valid rooted mountpoint", mountpoint), "InvalidMountpoint");

                                var normalizedMountpoint = NormalizeMountpoint(mountpoint);
                                var backendurl = remoteSource.Url;

                                ISourceProviderModule provider;
                                try
                                {
                                    provider = await SourceProviderLoader.CreateSourceProviderAsync(backendurl, normalizedMountpoint, options.RawOptions, cancellationToken).ConfigureAwait(false)
                                        ?? throw new UserInformationException($"The source \"{sanitizedUrl}\" is not supported", "SourceNotSupported");
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                                {
                                    if (options.AbortIfSourceMissing)
                                        throw new UserInformationException($"Failed to load source provider for \"{sanitizedUrl}\": {ex.Message}", "SourceProviderFailed", ex);
                                    else if (options.AllowMissingSource)
                                        continue;
                                    else
                                    {
                                        Log.WriteWarningMessage(LOGTAG, "SourceProviderFailed", ex, "Failed to load source provider for \"{0}\"", sanitizedUrl);
                                        continue;
                                    }
                                }

                                uninitializedProviders.Add(provider);

                                if (provider is ISnapshotAwareModule snapshotAware)
                                    snapshotAwareProviders.Add(snapshotAware);
                            }
                            else
                                throw new UserInformationException($"The source \"{sanitizedUrl}\" is not a supported format", "SourceFormatNotSupported");
                        }
                    }
                    else
                        throw new UserInformationException($"The source type \"{entry.Key}\" is not supported", "SourceTypeNotSupported");
                }

                // Create the prefix-based source providers (e.g. Hyper-V, MSSQL)
                foreach (var (module, matchedSources) in prefixProviderMatches)
                {
                    if (!module.IsSupported)
                    {
                        Log.WriteWarningMessage(LOGTAG, "PrefixProviderNotSupported", null, "The source provider \"{0}\" is not supported on this platform, skipping {1} source(s)", module.Key, matchedSources.Count);
                        continue;
                    }

                    // Let the provider adjust the options (e.g. force snapshot-policy)
                    // before the snapshot is created
                    module.PrepareOptions(matchedSources, options.RawOptions);

                    var provider = module.CreateForSources(matchedSources, options.RawOptions);
                    uninitializedProviders.Add(provider);
                    if (provider is ISnapshotAwareModule snapshotAware)
                        snapshotAwareProviders.Add(snapshotAware);
                }

                // Collect the paths the snapshot-aware providers read. They are part of the
                // snapshot, but are not sources, so the file source does not enumerate them
                var providerSnapshotPaths = new List<string>();
                foreach (var snapshotAware in snapshotAwareProviders)
                {
                    var paths = await snapshotAware.GetSnapshotPathsAsync(cancellationToken).ConfigureAwait(false);
                    if (paths != null)
                        providerSnapshotPaths.AddRange(paths);
                }

                // Create the snapshot service if we have any paths that need it
                if (fileSources.Count > 0 || providerSnapshotPaths.Count > 0)
                {
                    fileSnapshot = GetFileSnapshotService(fileSources, providerSnapshotPaths, options);

                    // Give the snapshot to snapshot-aware providers before initializing them
                    foreach (var snapshotAware in snapshotAwareProviders)
                        snapshotAware.SetSnapshotService(fileSnapshot);
                }

                // Create the file source with the snapshot; the file source disposes the snapshot it is given
                if (fileSources.Count > 0)
                {
                    results.Add(new LocalFileSource(fileSnapshot ?? GetFileSnapshotService(fileSources, [], options)));
                    snapshotOwned = fileSnapshot != null;
                }

                // Initialize the remote providers (now with snapshot available)
                foreach (var provider in uninitializedProviders)
                {
                    try
                    {
                        await provider.InitializeAsync(cancellationToken).ConfigureAwait(false);

                        // Without a file source, the snapshot is released together with
                        // the first provider that uses it
                        if (!snapshotOwned && fileSnapshot != null && provider is ISnapshotAwareModule)
                        {
                            results.Add(new SnapshotOwningSourceProvider(provider, fileSnapshot));
                            snapshotOwned = true;
                        }
                        else
                        {
                            results.Add(provider);
                        }
                    }
                    catch (Exception ex)
                    {
                        var sanitizedUrl = provider.MountedPath ?? "unknown";
                        if (options.AbortIfSourceMissing)
                            throw new UserInformationException($"Failed to initialize source provider for \"{sanitizedUrl}\": {ex.Message}", "SourceProviderFailed", ex);
                        else if (options.AllowMissingSource)
                            continue;
                        else
                        {
                            Log.WriteWarningMessage(LOGTAG, "SourceProviderFailed", ex, "Failed to initialize source provider for \"{0}\"", sanitizedUrl);
                            continue;
                        }
                    }
                }
            }
            catch
            {
                foreach (var provider in results)
                    (provider as IDisposable)?.Dispose();
                foreach (var provider in uninitializedProviders)
                    (provider as IDisposable)?.Dispose();
                if (!snapshotOwned)
                    fileSnapshot?.Dispose();

                throw;
            }

            // Every provider that would have used the snapshot failed to initialize
            if (!snapshotOwned)
                fileSnapshot?.Dispose();

            if (results.Count == 0)
                throw new UserInformationException("No sources were available for the backup", "NoSourcesAvailable");

            return results;
        }
    }

    /// <summary>
    /// A source provider that releases the snapshot it shares with the other providers
    /// when it is disposed. The snapshot is normally released by the <see cref="LocalFileSource"/>,
    /// so this wrapper is only used when there is none.
    /// </summary>
    /// <param name="inner">The provider that uses the snapshot</param>
    /// <param name="snapshotService">The snapshot to release with the provider</param>
    internal sealed class SnapshotOwningSourceProvider(ISourceProvider inner, ISnapshotService snapshotService) : ISourceProvider
    {
        /// <summary>
        /// The wrapped provider
        /// </summary>
        public ISourceProvider Inner => inner;

        /// <summary>
        /// The snapshot released with the provider
        /// </summary>
        public ISnapshotService SnapshotService => snapshotService;

        /// <inheritdoc />
        public string MountedPath => inner.MountedPath;

        /// <inheritdoc />
        public bool NeedsStoredMetadata => inner.NeedsStoredMetadata;
        /// <inheritdoc />
        public bool NeedsCaseSensitiveFilters => inner.NeedsCaseSensitiveFilters;

        /// <inheritdoc />
        public Task InitializeAsync(CancellationToken cancellationToken) => inner.InitializeAsync(cancellationToken);

        /// <inheritdoc />
        public Task TestAsync(CancellationToken cancellationToken) => inner.TestAsync(cancellationToken);

        /// <inheritdoc />
        public IAsyncEnumerable<ISourceProviderEntry> EnumerateAsync(CancellationToken cancellationToken) => inner.EnumerateAsync(cancellationToken);

        /// <inheritdoc />
        public Task<ISourceProviderEntry?> GetEntryAsync(string path, bool isFolder, CancellationToken cancellationToken) => inner.GetEntryAsync(path, isFolder, cancellationToken);

        /// <inheritdoc />
        public void Dispose()
        {
            try
            {
                inner.Dispose();
            }
            finally
            {
                snapshotService.Dispose();
            }
        }
    }
}
