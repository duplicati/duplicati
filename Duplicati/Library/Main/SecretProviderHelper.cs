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
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Main;

/// <summary>
/// Helper to apply secret provider to arguments
/// </summary>
public static class SecretProviderHelper
{
    /// <summary>
    /// The log tag
    /// </summary>
    private static readonly string LOGTAG = Log.LogTagFromType<SecretProviderLoader>();

    /// <summary>
    /// The default pattern to use for matching
    /// </summary>
    public const string DEFAULT_PATTERN = "$";

    /// <summary>
    /// The name of the option that disables secret providers
    /// </summary>
    public const string DISABLE_SECRET_PROVIDER_OPTION = "disable-secret-provider";

    /// <summary>
    /// The name of the legacy option that disables the default secret provider
    /// </summary>
    public const string DISABLE_DEFAULT_SECRET_PROVIDER_OPTION = "disable-default-secret-provider";

    /// <summary>
    /// The secret providers that can be disabled
    /// </summary>
    public enum DisableSecretProviderMode
    {
        /// <summary>
        /// No secret providers are disabled
        /// </summary>
        None,
        /// <summary>
        /// Both the regular and the default secret provider are disabled
        /// </summary>
        All,
        /// <summary>
        /// The default secret provider is disabled
        /// </summary>
        Default,
        /// <summary>
        /// The regular secret provider is disabled
        /// </summary>
        Regular
    }

    /// <summary>
    /// Reads the disable mode from the options.
    /// The legacy boolean option for disabling the default provider is treated as <see cref="DisableSecretProviderMode.Default"/>.
    /// </summary>
    /// <param name="options">The options to read</param>
    /// <returns>The disable mode</returns>
    public static DisableSecretProviderMode GetDisableMode(IReadOnlyDictionary<string, string?> options)
    {
        var mode = Library.Utility.Utility.ParseEnumOption(options, DISABLE_SECRET_PROVIDER_OPTION, DisableSecretProviderMode.None);
        if (!Library.Utility.Utility.ParseBoolOption(options, DISABLE_DEFAULT_SECRET_PROVIDER_OPTION))
            return mode;

        return mode switch
        {
            DisableSecretProviderMode.None => DisableSecretProviderMode.Default,
            DisableSecretProviderMode.Regular => DisableSecretProviderMode.All,
            _ => mode
        };
    }

    /// <summary>
    /// Checks if the regular secret provider is disabled
    /// </summary>
    /// <param name="mode">The disable mode</param>
    /// <returns><c>true</c> if the regular secret provider is disabled</returns>
    public static bool IsRegularDisabled(DisableSecretProviderMode mode)
        => mode is DisableSecretProviderMode.All or DisableSecretProviderMode.Regular;

    /// <summary>
    /// Checks if the default secret provider is disabled
    /// </summary>
    /// <param name="mode">The disable mode</param>
    /// <returns><c>true</c> if the default secret provider is disabled</returns>
    public static bool IsDefaultDisabled(DisableSecretProviderMode mode)
        => mode is DisableSecretProviderMode.All or DisableSecretProviderMode.Default;

    /// <summary>
    /// The different levels of caching permitted for the secrets
    /// </summary>
    public enum CachingLevel
    {
        /// <summary>
        /// Values are always fetched from the provider
        /// </summary>
        None,
        /// <summary>
        /// Values are cached in memory and used if the provider is not available
        /// </summary>
        InMemory,
        /// <summary>
        /// Values are cached in memory and saved to disk with encryption.
        /// If the provider is not available, the values are fetched from disk.
        /// </summary>
        Persistent
    }

    /// <summary>
    /// Wraps a secret provider with caching
    /// </summary>
    /// <param name="config">The configuration string</param>
    /// <param name="provider">The provider to wrap</param>
    /// <param name="cachingLevel">The caching level</param>
    /// <param name="persistedFolder">The folder to persist the cache to, which must only be accessible to the current user; null if the cache cannot be persisted</param>
    /// <param name="salt">The salt to use for hashing</param>
    /// <param name="pattern">The pattern to use for matching</param>
    /// <returns>The wrapped secret provider</returns>
    public static ISecretProvider WrapWithCache(string config, ISecretProvider provider, CachingLevel cachingLevel, string? persistedFolder, string salt, string? pattern)
        => new SecretProviderCached(config, provider, cachingLevel, persistedFolder, salt, pattern);

    /// <summary>
    /// Returns the effective caching level and pattern for a provider.
    /// Providers that are not wrapped with a cache report no caching and the default pattern.
    /// </summary>
    /// <param name="provider">The provider to inspect</param>
    /// <returns>The caching level and pattern in effect</returns>
    public static (CachingLevel CachingLevel, string Pattern) GetProviderSettings(ISecretProvider provider)
        => provider is SecretProviderCached cached
            ? (cached.CachingLevel, cached.Pattern)
            : (CachingLevel.None, DEFAULT_PATTERN);


    /// <summary>
    /// Gets the default secret provider, if any
    /// </summary>
    /// <param name="options">The options passed</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The default secret provider, or null if none is available</returns>
    public static async Task<ISecretProvider?> GetDefaultSecretProviderAsync(Dictionary<string, string?> options, CancellationToken cancellationToken)
    {
        var mode = GetDisableMode(options);
        if (IsDefaultDisabled(mode))
            return null;

        var providerConfig = options.GetValueOrDefault("secret-provider");
        if (!IsRegularDisabled(mode) && !string.IsNullOrWhiteSpace(providerConfig))
        {
            var provider = await SecretProviderLoader.CreateInstanceAsync(providerConfig, true, cancellationToken).ConfigureAwait(false);
            if (provider?.IsSetSupported == true)
                return provider;
        }

        try
        {
            return await SecretProviderLoader.GetDefaultSecretProviderForOperatingSystem(true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.WriteErrorMessage(LOGTAG, "FailedToGetDefaultSecretProvider", ex, "Failed to get default secret provider");
            return null;
        }
    }

    /// <summary>
    /// Applies the secret provider to the arguments.
    /// Note that this method modifes the arguments and options in place.
    /// </summary>
    /// <param name="realUriArguments">The arguments to modify, of type <see cref="System.Uri"/></param>
    /// <param name="internalUriArguments">The arguments to modify, of type <see cref="Library.Utility.RelaxedUri"/></param>
    /// <param name="options">The options to modify</param>
    /// <param name="fallbackProvider">The fallback provider to use if no provider is specified</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The secret provider</returns>
    public static async Task<ISecretProvider?> ApplySecretProviderAsync(System.Uri?[] realUriArguments, Library.Utility.RelaxedUri[] internalUriArguments, Dictionary<string, string?> options, ISecretProvider? fallbackProvider, CancellationToken cancellationToken)
    {
        if (IsRegularDisabled(GetDisableMode(options)))
            return null;

        var provider = options.GetValueOrDefault("secret-provider");
        if (string.IsNullOrWhiteSpace(provider) && fallbackProvider == null)
            return null;

        var pattern = options.GetValueOrDefault("secret-provider-pattern");

        ISecretProvider secretProvider;
        if (string.IsNullOrWhiteSpace(provider))
        {
            secretProvider = fallbackProvider
                ?? throw new InvalidOperationException("No secret provider specified");
        }
        else
        {
            var newProvider = await SecretProviderLoader.CreateInstanceAsync(provider, false, cancellationToken);

            // Weak salt, but semi-static
            string salt;
            using (var hasher = HashFactory.CreateHasher(HashFactory.SHA256))
                salt = Environment.MachineName.ComputeHashToHex(hasher);

            var cachingLevel = Library.Utility.Utility.ParseEnumOption(options, "secret-provider-cache", CachingLevel.None);

            var persistedFolder = cachingLevel == CachingLevel.Persistent ? GetPersistedCacheFolder() : null;
            secretProvider = WrapWithCache(provider, newProvider, cachingLevel, persistedFolder, salt, pattern);
            await secretProvider.InitializeAsync(new System.Uri(provider), cancellationToken).ConfigureAwait(false);
        }

        await ReplaceSecretsAsync(secretProvider, realUriArguments, internalUriArguments, options, GetEffectivePattern(options, secretProvider), cancellationToken).ConfigureAwait(false);
        return secretProvider;
    }

    /// <summary>
    /// Gets the folder to persist the secret cache in.
    /// The cache is encrypted with a key that can be derived from the configuration and the machine name,
    /// so it is the access to the folder that protects the secrets. For this reason the data folder is used,
    /// and not the temporary folder, which can be shared with other users.
    /// </summary>
    /// <returns>The folder, or null if there is no folder that is safe to use</returns>
    private static string? GetPersistedCacheFolder()
    {
        try
        {
            var folder = DataFolderManager.GetDataFolder(DataFolderManager.AccessMode.ProbeOnly);
            DataFolderManager.PrepareSecureDataFolder(folder, createIfMissing: true);
            return folder;
        }
        catch (Exception ex)
        {
            Log.WriteWarningMessage(LOGTAG, "PersistedCacheFolderError", ex, "The secrets are only cached in memory, because the data folder cannot be used: {0}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Gets the pattern that marks a value as the name of a secret: the one the options
    /// give, otherwise the one the provider was set up with, otherwise the default.
    /// </summary>
    /// <param name="options">The options that may carry the pattern</param>
    /// <param name="provider">The provider the secrets are resolved with</param>
    /// <returns>The pattern</returns>
    public static string GetEffectivePattern(IReadOnlyDictionary<string, string?> options, ISecretProvider provider)
    {
        var pattern = options.GetValueOrDefault("secret-provider-pattern");
        if (string.IsNullOrWhiteSpace(pattern) && provider is SecretProviderCached cached)
            pattern = cached.Pattern;

        return string.IsNullOrWhiteSpace(pattern) ? DEFAULT_PATTERN : pattern;
    }

    /// <summary>
    /// Helper method that finds all secrets matching the prefix and replaces them with the resolved values
    /// </summary>
    /// <param name="provider">The secret provider to use</param>
    /// <param name="realUriArguments">The arguments to modify, of type <see cref="System.Uri"/></param>
    /// <param name="internalUriArguments">The arguments to modify, of type <see cref="Library.Utility.RelaxedUri"/></param>
    /// <param name="options">Any options to update</param>
    /// <param name="matchpattern">The prefix to look for</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    public static async Task ReplaceSecretsAsync(ISecretProvider provider, System.Uri?[] realUriArguments, Library.Utility.RelaxedUri[] internalUriArguments, Dictionary<string, string?> options, string matchpattern, CancellationToken cancelToken)
    {
        // Unwrap ${} to support ${name is long}
        var suffix = string.Empty;
        var matcher = @"(\w|_|-|/)";
        if (matchpattern.EndsWith("{}") || matchpattern.EndsWith("()") || matchpattern.EndsWith("[]"))
        {
            suffix = matchpattern[^1..];
            matchpattern = matchpattern[..^1];
            matcher = @"[^" + Regex.Escape(suffix) + "]";
        }

        // For the values, they could be urls, so we need to look inside the strings
        var pattern = new Regex(@$"{Regex.Escape(matchpattern)}(?<key>{matcher}+){Regex.Escape(suffix)}", RegexOptions.ExplicitCapture);

        // Collect all partial matches, so we can report them later
        var partialMatches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // When we get the secrets, replace these values
        var optionsMap = options
            .Where(x => !x.Key.StartsWith("secret-provider", StringComparison.OrdinalIgnoreCase))
            .Select(x => (x.Key, Secret: GetKeyEx(x.Value, pattern, matchpattern, partialMatches)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Secret))
            .GroupBy(x => x.Secret!)
            .ToDictionary(x => x.Key, x => x.Select(y => y.Key).ToArray());

        var realUriMap = realUriArguments
            .Zip(Enumerable.Range(0, realUriArguments.Length))
            .Where(x => !string.IsNullOrWhiteSpace(x.First?.Query))
            .Select(x => (Source: x.Second, Params: HttpUtility.ParseQueryString(x.First!.Query)))
            .SelectMany(x => x.Params.AllKeys.Select(k => (Source: x.Source, Key: k, Value: x.Params[k])))
            .Select(x => (x.Source, x.Key, Secret: GetKeyEx(x.Value, pattern, matchpattern, partialMatches)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Secret))
            .GroupBy(x => x.Secret!)
            .ToDictionary(x => x.Key, x => x.Select(y => (y.Source, y.Key)).ToArray());

        var internalUriMap = internalUriArguments
            .Zip(Enumerable.Range(0, internalUriArguments.Length))
            .Select(x => (Source: x.Second, Value: x.First))
            .Where(x => !string.IsNullOrWhiteSpace(x.Value.Query))
            .Select(x => (Source: x.Source, Params: x.Value.QueryParameters))
            .SelectMany(x => x.Params.AllKeys.Select(k => (Source: x.Source, Key: k, Value: x.Params[k])))
            .Select(x => (x.Source, x.Key, Secret: GetKeyEx(x.Value, pattern, matchpattern, partialMatches)))
            .Where(x => !string.IsNullOrWhiteSpace(x.Secret))
            .GroupBy(x => x.Secret!)
            .ToDictionary(x => x.Key, x => x.Select(y => (y.Source, y.Key)).ToArray());

        var secrets = realUriMap.Keys
            .Concat(internalUriMap.Keys)
            .Concat(optionsMap.Keys)
            .Distinct()
            .ToArray();

        // If there are partial matches, log them
        if (partialMatches.Count > 0)
            Log.WriteWarningMessage(LOGTAG, "SecretProviderPartialMatches", null, "Found {0} partial secret matches where the value starts with the pattern {1}, value transformation not applied to those", partialMatches.Count, matchpattern);

        if (secrets.Length == 0)
            return;

        var translated = await provider.ResolveSecretsAsync(secrets, cancelToken).ConfigureAwait(false);

        // Sanity check the results to guard against faulty providers
        if (translated.Any(x => string.IsNullOrWhiteSpace(x.Value)))
            throw new InvalidOperationException("The secret provider returned an empty key");

        // Sanity check the results to guard against faulty providers
        if (secrets.Any(x => !translated.ContainsKey(x)))
            throw new InvalidOperationException("The secret provider did not return all values");

        // Update options by replacing values
        foreach (var v in optionsMap)
            foreach (var k in v.Value)
                options[k] = translated[v.Key];

        // Update real uri arguments by replacing values
        foreach (var v in realUriMap)
            foreach (var (s, k) in v.Value)
            {
                // System.UriBuilder collapses host-less urls with schemes it does
                // not know ("s3://" becomes "s3:/"), so the query is replaced
                // through the relaxed parser and re-imported into System.Uri
                var uri = new Library.Utility.RelaxedUri(realUriArguments[s]!.OriginalString);
                var query = HttpUtility.ParseQueryString(uri.Query ?? string.Empty);
                query[k] = translated[v.Key];
                realUriArguments[s] = new System.Uri(uri.SetQuery(query.ToString()).ToString());
            }

        // Update internal uri arguments by replacing values
        foreach (var v in internalUriMap)
            foreach (var (s, k) in v.Value)
            {
                var uri = internalUriArguments[s];
                var kp = uri.GetEncodedQueryParameters();
                kp[k] = Library.Utility.UrlEncoding.UrlEncode(translated[v.Key]);
                uri = uri.SetQuery(Library.Utility.UrlEncoding.BuildUriQuery(kp, true));
                internalUriArguments[s] = uri;
            }

        return;
    }

    /// <summary>
    /// Resolves a single secret from the provider
    /// </summary>
    /// <param name="provider">The secret provider</param>
    /// <param name="name">The name of the secret</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The resolved secret</returns>
    public static async Task<string> ResolveSecretAsync(this ISecretProvider provider, string name, CancellationToken cancelToken)
        => (await provider.ResolveSecretsAsync([name], cancelToken).ConfigureAwait(false))[name];

    /// <summary>
    /// Gets the key from a value using the pattern, and also collects partial matches
    /// </summary>
    /// <param name="value">The value to get the key from</param>
    /// <param name="pattern">The pattern to use</param>
    /// <param name="prefix">The prefix to look for</param>
    /// <param name="partialMatches">A set to collect partial matches</param>
    /// <returns>>The key or null if not found</returns>
    private static string? GetKeyEx(string? value, Regex pattern, string prefix, HashSet<string> partialMatches)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var match = GetKey(value, pattern);
        if (match != null)
            return match;

        // If the value starts with the prefix, but does not match the pattern, it is a partial match
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            partialMatches.Add(value);

        return null;
    }

    /// <summary>
    /// Gets the key from a value using the pattern
    /// </summary>
    /// <param name="value">The value to get the key from</param>
    /// <param name="pattern">The pattern to use</param>
    /// <returns>The key or null if not found</returns>
    private static string? GetKey(string? value, Regex pattern)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var match = pattern.Match(value);
        if (!match.Success || string.IsNullOrWhiteSpace(match.Groups["key"].Value) || match.Length != value.Length)
            return null;

        return match.Groups["key"].Value;
    }

    /// <summary>
    /// A cache for secret provider values
    /// </summary>
    private class SecretProviderCached : ISecretProvider
    {
        /// <summary>
        /// The provider being cached
        /// </summary>
        private readonly ISecretProvider _provider;
        /// <summary>
        /// A flag indicating if the provider has been initialized
        /// </summary>
        private bool _initialized;
        /// <summary>
        /// The caching level
        /// </summary>
        private readonly CachingLevel _cachingLevel;
        /// <summary>
        /// The configuration string
        /// </summary>
        private readonly string _config;
        /// <summary>
        /// The salt used for hashing and uniqueness
        /// </summary>
        private readonly string _salt;
        /// <summary>
        /// The persisted file; null if not persistent
        /// </summary>
        private readonly string? _persistedFile;
        /// <summary>
        /// The passphrase used to encrypt the persisted file
        /// </summary>
        private readonly string? _passphrase;
        /// <summary>
        /// The lock object guarding _cache
        /// </summary>
        private static readonly object _lock = new();
        /// <summary>
        /// The in-memory cache of secrets
        /// </summary>
        private static readonly Dictionary<string, Dictionary<string, string>> _cache = new();

        /// <summary>
        /// The pattern associated with the provider
        /// </summary>
        public string Pattern { get; }

        /// <summary>
        /// The caching level associated with the provider
        /// </summary>
        public CachingLevel CachingLevel => _cachingLevel;

        /// <summary>
        /// Creates a new instance of the secret provider cache
        /// </summary>
        /// <param name="config">The configuration string</param>
        /// <param name="provider">The provider to cache</param>
        /// <param name="cachingLevel">The caching level</param>
        /// <param name="persistedFolder">The folder to persist the cache to, which must only be accessible to the current user; null if the cache cannot be persisted</param>
        /// <param name="salt">The salt to use for hashing</param>
        /// <param name="pattern">The pattern to use for matching</param>
        public SecretProviderCached(string config, ISecretProvider provider, CachingLevel cachingLevel, string? persistedFolder, string salt, string? pattern)
        {
            _provider = provider;
            _cachingLevel = cachingLevel;
            _config = config;
            _salt = salt;
            Pattern = pattern ?? DEFAULT_PATTERN;
            if (cachingLevel == CachingLevel.Persistent && !string.IsNullOrWhiteSpace(persistedFolder))
            {
                // Create a unique file name for the cache, tied to the configuration.
                var name = Convert.ToHexString(Library.Utility.Utility.RepeatedHashWithSalt(config, salt))[..24].ToLowerInvariant();
                _persistedFile = Path.Combine(persistedFolder, $"secret-cache-{name}.json.aes");

                // If either the salt of the config changes, we loose the cache, both the filename and password will fail.
                // Note that both values can be guessed, so the folder must keep other users from reading the file.
                using (var hasher = HashFactory.CreateHasher(HashFactory.SHA256))
                    _passphrase = Convert.ToBase64String($"{_salt}:{_config}".ComputeHash(hasher));
            }
            else
            {
                _persistedFile = null;
                _passphrase = null;
            }
        }

        /// <inheritdoc/>
        public string Key => _provider.Key;

        /// <inheritdoc/>
        public string DisplayName => _provider.DisplayName;

        /// <inheritdoc/>
        public string Description => _provider.Description;

        /// <inheritdoc />
        public Task<bool> IsSupported(CancellationToken cancellationToken) => _provider.IsSupported(cancellationToken);

        /// <inheritdoc />
        public bool IsSetSupported => _provider.IsSetSupported;

        /// <inheritdoc/>
        public IList<ICommandLineArgument> SupportedCommands => _provider.SupportedCommands;

        /// <inheritdoc/>
        public async Task InitializeAsync(System.Uri config, CancellationToken cancellationToken)
        {
            try
            {
                // Always initialize the provider, and use this if possible
                await _provider.InitializeAsync(config, cancellationToken).ConfigureAwait(false);
                _initialized = true;
            }
            catch
            {
                if (_cachingLevel == CachingLevel.None)
                    throw;
                if (_cachingLevel == CachingLevel.InMemory && !_cache.ContainsKey(_config))
                    throw;
                if (_cachingLevel == CachingLevel.Persistent)
                {
                    await LoadCacheAsync(cancellationToken).ConfigureAwait(false);
                    if (!_cache.ContainsKey(_config))
                        throw;
                }
            }
        }

        /// <summary>
        /// Loads the cache from disk, failing silently if the file could not be read
        /// </summary>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>An awaitable task</returns>
        private async Task LoadCacheAsync(CancellationToken cancellationToken)
        {
            bool tryLoad;
            lock (_lock)
                tryLoad = _cachingLevel == CachingLevel.Persistent && !_cache.ContainsKey(_config) && File.Exists(_persistedFile);

            if (tryLoad && !string.IsNullOrEmpty(_passphrase))
            {
                // Load from disk
                try
                {
                    using (var fs = new FileStream(_persistedFile!, FileMode.Open, FileAccess.Read))
                    using (var ms = new MemoryStream())
                    {
                        var decOpts = SharpAESCrypt.DecryptionOptions.Default with { LeaveOpen = true };
                        await SharpAESCrypt.AESCrypt.DecryptAsync(_passphrase, fs, ms, decOpts, cancellationToken).ConfigureAwait(false);

                        ms.Position = 0;
                        var res = await System.Text.Json.JsonSerializer.DeserializeAsync<Dictionary<string, string>>(ms, cancellationToken: cancellationToken).ConfigureAwait(false)
                            ?? throw new InvalidOperationException("Failed to deserialize the cache");

                        lock (_lock)
                            if (!_cache.ContainsKey(_config))
                                _cache[_config] = res;
                    }
                }
                catch (Exception ex)
                {
                    Log.WriteWarningMessage(LOGTAG, "LoadPersistedCacheError", ex, "Failed to load cache from disk: {0}", ex.Message);
                }
            }
        }

        /// <summary>
        /// Saves the cache to disk
        /// </summary>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>An awaitable task</returns>
        private async Task SaveCacheAsync(CancellationToken cancellationToken)
        {
            bool trySave;
            lock (_lock)
                trySave = _initialized && _cachingLevel == CachingLevel.Persistent && _cache.ContainsKey(_config);

            if (trySave && !string.IsNullOrEmpty(_passphrase))
            {
                try
                {
                    using (var ms = new MemoryStream())
                    {
                        Dictionary<string, string> data;
                        lock (_lock)
                            data = _cache[_config].ToDictionary(k => k.Key, k => k.Value);

                        await System.Text.Json.JsonSerializer.SerializeAsync(ms, data, cancellationToken: cancellationToken).ConfigureAwait(false);
                        ms.Position = 0;

                        var encOpts = SharpAESCrypt.EncryptionOptions.Default;

                        // Write to a new file that only the current user can access, and then move it in place.
                        // This replaces an existing file or link, instead of writing through it.
                        using (var tempFile = TempFile.CreateInFolder(Path.GetDirectoryName(_persistedFile)!, false))
                        {
                            using (var fs = new FileStream(tempFile, FileMode.Open, FileAccess.Write))
                                await SharpAESCrypt.AESCrypt.EncryptAsync(_passphrase, ms, fs, encOpts, cancellationToken).ConfigureAwait(false);

                            File.Move(tempFile, _persistedFile!, true);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.WriteWarningMessage(LOGTAG, "SavePersistedCacheError", ex, "Failed to save cache to disk: {0}", ex.Message);
                }
            }
        }

        /// <summary>
        /// Gets the cached values for the given keys
        /// </summary>
        /// <param name="keys">The keys to get</param>
        /// <returns>The cached values or null if not found</returns>
        private Dictionary<string, string>? GetFromCache(IEnumerable<string> keys)
        {
            if (_cachingLevel == CachingLevel.InMemory || _cachingLevel == CachingLevel.Persistent)
            {
                lock (_lock)
                    if (_cache.ContainsKey(_config) && keys.All(x => _cache[_config].ContainsKey(x)))
                        return keys.ToDictionary(k => k, k => _cache[_config][k]);
            }

            return null;

        }

        /// <inheritdoc/>
        public async Task<Dictionary<string, string>> ResolveSecretsAsync(IEnumerable<string> keys, CancellationToken cancellationToken)
        {
            // Don't call the provider if it was not initialized
            if (!_initialized)
            {
                var cached = GetFromCache(keys);
                if (cached != null)
                    return cached;

                throw new InvalidOperationException("The provider has not been initialized");
            }

            // Always call the provider to get fresh values, if it was initialized
            Dictionary<string, string> result;
            try
            {
                result = await _provider.ResolveSecretsAsync(keys, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (_cachingLevel == CachingLevel.None)
                    throw;

                if (_cachingLevel == CachingLevel.InMemory || _cachingLevel == CachingLevel.Persistent)
                {
                    var cached = GetFromCache(keys);
                    if (cached != null)
                        return cached;
                }

                throw;
            }

            // We have a result, cache it
            if (_cachingLevel == CachingLevel.InMemory || _cachingLevel == CachingLevel.Persistent)
            {
                lock (_lock)
                {
                    if (!_cache.ContainsKey(_config))
                    {
                        _cache[_config] = result;
                    }
                    else
                    {
                        foreach (var k in result)
                            _cache[_config][k.Key] = k.Value;
                    }
                }

                if (_cachingLevel == CachingLevel.Persistent)
                    await SaveCacheAsync(cancellationToken).ConfigureAwait(false);
            }


            return result;
        }

        /// <inheritdoc />
        public async Task SetSecretAsync(string key, string value, bool overwrite, CancellationToken cancellationToken)
        {
            if (!_initialized)
                throw new InvalidOperationException("The provider has not been initialized");

            await _provider.SetSecretAsync(key, value, overwrite, cancellationToken).ConfigureAwait(false);

            if (_cachingLevel == CachingLevel.InMemory || _cachingLevel == CachingLevel.Persistent)
            {
                lock (_lock)
                {
                    if (!_cache.ContainsKey(_config))
                        _cache[_config] = new Dictionary<string, string>();

                    _cache[_config][key] = value;
                }

                if (_cachingLevel == CachingLevel.Persistent)
                    await SaveCacheAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }
}