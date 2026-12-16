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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Operation;
using Duplicati.Library.Utility;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using StringAssert = NUnit.Framework.Legacy.StringAssert;

namespace Duplicati.UnitTest;

public class SecretProviderHelperTests : BasicSetupHelper
{
    private class MockedSecretProvider : ISecretProvider
    {
        public string Key => "mock";

        public string DisplayName => "";

        public string Description => "";

        public Dictionary<string, string?> Secrets { get; set; } = new();

        public IList<ICommandLineArgument> SupportedCommands => [];

        public Task<bool> IsSupported(CancellationToken cancellationToken) => Task.FromResult(true);

        public bool IsSetSupported => true;

        public bool ThrowOnInit { get; set; }

        public Task InitializeAsync(System.Uri config, CancellationToken cancellationToken)
        {
            if (ThrowOnInit)
                throw new InvalidOperationException("Initialization failed");

            return Task.CompletedTask;
        }

        public Task<Dictionary<string, string?>> ResolveSecretsAsync(IEnumerable<string> keys, CancellationToken cancellationToken)
        {
            var result = new Dictionary<string, string?>();
            foreach (var key in keys)
            {
                if (!Secrets.TryGetValue(key, out var value))
                    throw new UserInformationException($"The key '{key}' was not found", "KeyNotFound");

                result[key] = value;
            }

            return Task.FromResult(result);
        }

        public Task SetSecretAsync(string key, string value, bool overwrite, CancellationToken cancellationToken)
        {
            if (!overwrite && Secrets.ContainsKey(key))
                throw new UserInformationException($"The key '{key}' already exists", "KeyAlreadyExists");
            Secrets[key] = value;
            return Task.CompletedTask;
        }
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplaceSecretsWithDefaultSettingsAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";
        secretProvider.Secrets["key2"] = "secret2";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "value1"},
            {"key2", "$key2"},
            {"key3", "value3$key"},
        };

        var argsSys = new[] {
            new System.Uri("test://host/?pass=$key2&user=$key1&other=123")
        };

        var argsInternal = new[] {
            new Library.Utility.RelaxedUri("test://host?pass=$key2&user=$key1&other=123")
        };

        await SecretProviderHelper.ApplySecretProviderAsync(argsSys, argsInternal, settings, secretProvider, CancellationToken.None);

        Assert.AreEqual("value1", settings["key1"]);
        Assert.AreEqual("secret2", settings["key2"]);
        Assert.AreEqual("value3$key", settings["key3"]);
        Assert.AreEqual("test://host/?pass=secret2&user=secret1&other=123", argsSys[0].ToString());
        Assert.AreEqual("test://host?pass=secret2&user=secret1&other=123", argsInternal[0].ToString());
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplaceSecretsInHostlessSystemUriAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";

        var settings = new Dictionary<string, string?>();

        // System.UriBuilder collapses host-less urls with schemes it does not
        // know ("test://?..." becomes "test:/?..."); the replacement must keep
        // the '//' intact
        var argsSys = new[] {
            new System.Uri("test://?pass=$key1&other=123")
        };

        var argsInternal = Array.Empty<Library.Utility.RelaxedUri>();

        await SecretProviderHelper.ApplySecretProviderAsync(argsSys, argsInternal, settings, secretProvider, CancellationToken.None);

        Assert.AreEqual("test:///?pass=secret1&other=123", argsSys[0].ToString());
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplaceSecretsWithIpv6HostAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";

        var settings = new Dictionary<string, string?>();

        // The brackets of an IPv6 literal host must survive the round-trip
        // through the relaxed parser, or the re-import into System.Uri fails
        var argsSys = new[] {
            new System.Uri("http://[::1]:8080/path?pass=$key1&other=123")
        };

        var argsInternal = Array.Empty<Library.Utility.RelaxedUri>();

        await SecretProviderHelper.ApplySecretProviderAsync(argsSys, argsInternal, settings, secretProvider, CancellationToken.None);

        Assert.AreEqual("http://[::1]:8080/path?pass=secret1&other=123", argsSys[0].ToString());
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplaceSecretsWithSlashKeysAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";
        secretProvider.Secrets["key/with/slash"] = "secret2";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "value1"},
            {"key2", "$key/with/slash"},
            {"key3", "value3$key"},
        };

        var argsSys = new[] {
            new System.Uri("test://host/?pass=$key/with/slash&user=$key1&other=123")
        };

        var argsInternal = new[] {
            new Library.Utility.RelaxedUri("test://host?pass=$key/with/slash&user=$key1&other=123")
        };

        await SecretProviderHelper.ApplySecretProviderAsync(argsSys, argsInternal, settings, secretProvider, CancellationToken.None);

        Assert.AreEqual("value1", settings["key1"]);
        Assert.AreEqual("secret2", settings["key2"]);
        Assert.AreEqual("value3$key", settings["key3"]);
        Assert.AreEqual("test://host/?pass=secret2&user=secret1&other=123", argsSys[0].ToString());
        Assert.AreEqual("test://host?pass=secret2&user=secret1&other=123", argsInternal[0].ToString());
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplaceSecretsWithDashKeysAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";
        secretProvider.Secrets["key-with-dash"] = "secret2";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "value1"},
            {"key2", "$key-with-dash"},
            {"key3", "value3$key"},
        };

        var argsSys = new[] {
            new System.Uri("test://host/?pass=$key-with-dash&user=$key1&other=123")
        };

        var argsInternal = new[] {
            new Library.Utility.RelaxedUri("test://host?pass=$key-with-dash&user=$key1&other=123")
        };

        await SecretProviderHelper.ApplySecretProviderAsync(argsSys, argsInternal, settings, secretProvider, CancellationToken.None);

        Assert.AreEqual("value1", settings["key1"]);
        Assert.AreEqual("secret2", settings["key2"]);
        Assert.AreEqual("value3$key", settings["key3"]);
        Assert.AreEqual("test://host/?pass=secret2&user=secret1&other=123", argsSys[0].ToString());
        Assert.AreEqual("test://host?pass=secret2&user=secret1&other=123", argsInternal[0].ToString());
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplacesSecretsWithUrlEscapingAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret 1%&+abc";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "$key1"}
        };

        var argsSys = new[] {
            new System.Uri("test://host/?pass=$key1&user=user")
        };

        var argsInternal = new[] {
            new Library.Utility.RelaxedUri("test://host?pass=$key1&user=user")
        };

        await SecretProviderHelper.ApplySecretProviderAsync(argsSys, argsInternal, settings, secretProvider, CancellationToken.None);

        // Check no escaping is done for options
        Assert.AreEqual("secret 1%&+abc", settings["key1"]);

        // Check escaping is done for the URL
        Assert.AreEqual("test://host/?pass=secret+1%25%26%2Babc&user=user".ToLowerInvariant(), argsSys[0].ToString().ToLowerInvariant());
        Assert.AreEqual("test://host?pass=secret+1%25%26%2Babc&user=user", argsInternal[0].ToString());
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplaceSecretsWithExtendedPatternAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";
        secretProvider.Secrets["key2"] = "secret2";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "value1"},
            {"key2", "${key2}"},
            {"key3", "value3${key}"},
            {"secret-provider-pattern", "${}"},
        };

        var argsSys = new[] {
            new System.Uri("test://host/?pass=${key2}&user=${key1}&other=123"),
        };

        var argsInternal = new[] {
            new Library.Utility.RelaxedUri("test://host?pass=${key2}&user=${key1}&other=123"),
        };

        await SecretProviderHelper.ApplySecretProviderAsync(argsSys, argsInternal, settings, secretProvider, CancellationToken.None);

        Assert.AreEqual("value1", settings["key1"]);
        Assert.AreEqual("secret2", settings["key2"]);
        Assert.AreEqual("value3${key}", settings["key3"]);
        Assert.AreEqual("test://host/?pass=secret2&user=secret1&other=123", argsSys[0].ToString());
        Assert.AreEqual("test://host?pass=secret2&user=secret1&other=123", argsInternal[0].ToString());
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplaceSecretsWithExtendedLongPatternAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";
        secretProvider.Secrets["key2"] = "secret2";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "value1"},
            {"key2", ":sec{key2}"},
            {"key3", "value3:sec{key}"},
            {"secret-provider-pattern", ":sec{}"},
        };

        var argsSys = new[] {
            new System.Uri("test://host/?pass=:sec{key2}&user=:sec{key1}&other=123"),
        };

        var argsInternal = new[] {
            new Library.Utility.RelaxedUri("test://host?pass=:sec{key2}&user=:sec{key1}&other=123"),
        };

        await SecretProviderHelper.ApplySecretProviderAsync(argsSys, argsInternal, settings, secretProvider, CancellationToken.None);

        Assert.AreEqual("value1", settings["key1"]);
        Assert.AreEqual("secret2", settings["key2"]);
        Assert.AreEqual("value3:sec{key}", settings["key3"]);
        Assert.AreEqual("test://host/?pass=secret2&user=secret1&other=123", argsSys[0].ToString());
        Assert.AreEqual("test://host?pass=secret2&user=secret1&other=123", argsInternal[0].ToString());
    }

    [Test]
    [Category("SecretHelper")]
    public async Task DisableRegularSkipsReplacementAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "$key1"},
            {SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION, "regular"}
        };

        var argsInternal = new[] {
            new Library.Utility.RelaxedUri("test://host?pass=$key1")
        };

        var result = await SecretProviderHelper.ApplySecretProviderAsync([], argsInternal, settings, secretProvider, CancellationToken.None);

        Assert.IsNull(result);
        Assert.AreEqual("$key1", settings["key1"]);
        Assert.AreEqual("test://host?pass=$key1", argsInternal[0].ToString());
    }

    [Test]
    [Category("SecretHelper")]
    public async Task DisableAllSkipsReplacementAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "$key1"},
            {SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION, "All"}
        };

        var result = await SecretProviderHelper.ApplySecretProviderAsync([], [], settings, secretProvider, CancellationToken.None);

        Assert.IsNull(result);
        Assert.AreEqual("$key1", settings["key1"]);
    }

    [Test]
    [Category("SecretHelper")]
    public async Task DisableDefaultStillReplacesAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "$key1"},
            {SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION, "Default"}
        };

        var result = await SecretProviderHelper.ApplySecretProviderAsync([], [], settings, secretProvider, CancellationToken.None);

        Assert.AreSame(secretProvider, result);
        Assert.AreEqual("secret1", settings["key1"]);
    }

    [Test]
    [Category("SecretHelper")]
    public async Task DisableDefaultReturnsNoDefaultProviderAsync()
    {
        foreach (var mode in new[] { "Default", "All" })
        {
            var settings = new Dictionary<string, string?>
            {
                {SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION, mode}
            };

            Assert.IsNull(await SecretProviderHelper.GetDefaultSecretProviderAsync(settings, CancellationToken.None), mode);
        }
    }

    [Test]
    [Category("SecretHelper")]
    public void GetDisableModeMapsLegacyOption()
    {
        Assert.AreEqual(SecretProviderHelper.DisableSecretProviderMode.None,
            SecretProviderHelper.GetDisableMode(new Dictionary<string, string?>()));

        Assert.AreEqual(SecretProviderHelper.DisableSecretProviderMode.Regular,
            SecretProviderHelper.GetDisableMode(new Dictionary<string, string?> { { SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION, "regular" } }));

        Assert.AreEqual(SecretProviderHelper.DisableSecretProviderMode.Default,
            SecretProviderHelper.GetDisableMode(new Dictionary<string, string?> { { SecretProviderHelper.DISABLE_DEFAULT_SECRET_PROVIDER_OPTION, "true" } }));

        Assert.AreEqual(SecretProviderHelper.DisableSecretProviderMode.All,
            SecretProviderHelper.GetDisableMode(new Dictionary<string, string?> {
                { SecretProviderHelper.DISABLE_DEFAULT_SECRET_PROVIDER_OPTION, "true" },
                { SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION, "regular" } }));

        Assert.AreEqual(SecretProviderHelper.DisableSecretProviderMode.All,
            SecretProviderHelper.GetDisableMode(new Dictionary<string, string?> {
                { SecretProviderHelper.DISABLE_DEFAULT_SECRET_PROVIDER_OPTION, "false" },
                { SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION, "all" } }));

        Assert.AreEqual(SecretProviderHelper.DisableSecretProviderMode.Default,
            SecretProviderHelper.GetDisableMode(new Dictionary<string, string?> {
                { SecretProviderHelper.DISABLE_DEFAULT_SECRET_PROVIDER_OPTION, "true" },
                { SecretProviderHelper.DISABLE_SECRET_PROVIDER_OPTION, "default" } }));
    }

    [Test]
    [Category("SecretHelper")]
    public async Task CachedProviderRetainsPatternAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["sec1"] = "secret1";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "!ext{sec1}"}
        };

        var cachedProvider = SecretProviderHelper.WrapWithCache("", secretProvider, SecretProviderHelper.CachingLevel.InMemory, null, "salt", "!ext{}");
        await cachedProvider.InitializeAsync(new System.Uri("mock://"), CancellationToken.None);

        await SecretProviderHelper.ApplySecretProviderAsync([], [], settings, cachedProvider, CancellationToken.None);

        Assert.AreEqual("secret1", settings["key1"]);

        settings["key1"] = "!ext{sec1}";

        await SecretProviderHelper.ApplySecretProviderAsync([], [], settings, cachedProvider, CancellationToken.None);

        Assert.AreEqual("secret1", settings["key1"]);
    }

    [Test]
    [Category("SecretHelper")]
    public void ReplaceFailsIfKeyIsMissing()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "value1"},
            {"key2", "$key2"},
        };

        var argsSys = new[] {
            new System.Uri("test://host?pass=$key2&user=$key1&other=123"),
        };

        var argsInternal = new[] {
            new Library.Utility.RelaxedUri("test://host?pass=$key2&user=$key1&other=123"),
        };

        Assert.ThrowsAsync<UserInformationException>(() => SecretProviderHelper.ApplySecretProviderAsync(argsSys, argsInternal, settings, secretProvider, CancellationToken.None));
    }

    [Test]
    [Category("SecretHelper")]
    public void ReplaceFailsIfValueIsEmpty()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";
        secretProvider.Secrets["key2"] = "";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "value1"},
            {"key2", "$key2"},
        };

        var argsSys = new[] {
            new System.Uri("test://host?pass=$key2&user=$key1&other=123"),
        };

        var argsInternal = new[] {
            new Library.Utility.RelaxedUri("test://host?pass=$key2&user=$key1&other=123"),
        };

        Assert.ThrowsAsync<InvalidOperationException>(() => SecretProviderHelper.ApplySecretProviderAsync(argsSys, argsInternal, settings, secretProvider, CancellationToken.None));
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplaceUsesInMemoryCacheAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";
        secretProvider.Secrets["key2"] = "secret2";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "$key1"},
            {"key2", "$key2"}
        };

        var cachedProvider = SecretProviderHelper.WrapWithCache("", secretProvider, SecretProviderHelper.CachingLevel.InMemory, null, "salt", null);
        await cachedProvider.InitializeAsync(new System.Uri("mock://"), CancellationToken.None);

        await SecretProviderHelper.ApplySecretProviderAsync([], [], settings, cachedProvider, CancellationToken.None);

        secretProvider.Secrets = new();

        settings["key1"] = "$key1";
        settings["key2"] = "$key2";

        await SecretProviderHelper.ApplySecretProviderAsync([], [], settings, cachedProvider, CancellationToken.None);

        Assert.AreEqual("secret1", settings["key1"]);
        Assert.AreEqual("secret2", settings["key2"]);
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplaceUsesPersistedCacheAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";
        secretProvider.Secrets["key2"] = "secret2";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "$key1"},
            {"key2", "$key2"}
        };

        using var tempFolder = new TempFolder();
        var cachedProvider = SecretProviderHelper.WrapWithCache("", secretProvider, SecretProviderHelper.CachingLevel.Persistent, tempFolder, "salt", null);
        await cachedProvider.InitializeAsync(new System.Uri("mock://"), CancellationToken.None);

        await SecretProviderHelper.ApplySecretProviderAsync([], [], settings, cachedProvider, CancellationToken.None);

        secretProvider.Secrets = new();

        settings["key1"] = "$key1";
        settings["key2"] = "$key2";

        await SecretProviderHelper.ApplySecretProviderAsync([], [], settings, cachedProvider, CancellationToken.None);

        Assert.AreEqual("secret1", settings["key1"]);
        Assert.AreEqual("secret2", settings["key2"]);
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplaceUsesPersistedCacheOnRestartAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";
        secretProvider.Secrets["key2"] = "secret2";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "$key1"},
            {"key2", "$key2"}
        };

        using var tempFolder = new TempFolder();
        var cachedProvider = SecretProviderHelper.WrapWithCache("", secretProvider, SecretProviderHelper.CachingLevel.Persistent, tempFolder, "salt", null);
        await cachedProvider.InitializeAsync(new System.Uri("mock://"), CancellationToken.None);

        await SecretProviderHelper.ApplySecretProviderAsync([], [], settings, cachedProvider, CancellationToken.None);

        settings["key1"] = "$key1";
        settings["key2"] = "$key2";

        // Create a new instance of the provider that is unavailable
        cachedProvider = SecretProviderHelper.WrapWithCache("", secretProvider, SecretProviderHelper.CachingLevel.Persistent, tempFolder, "salt", null);
        secretProvider.Secrets = new();
        secretProvider.ThrowOnInit = true;

        await cachedProvider.InitializeAsync(new System.Uri("mock://"), CancellationToken.None);

        await SecretProviderHelper.ApplySecretProviderAsync([], [], settings, cachedProvider, CancellationToken.None);

        Assert.AreEqual("secret1", settings["key1"]);
        Assert.AreEqual("secret2", settings["key2"]);
    }

    /// <summary>
    /// Runs the action with the data folder and the temporary folder set to the given folders
    /// </summary>
    private static async Task WithFoldersAsync(string dataFolder, string tempFolder, Func<Task> action)
    {
        var portableModeEnvName = $"{AutoUpdateSettings.AppName}__{DataFolderManager.PORTABLE_MODE_OPTION.Replace('-', '_')}".ToUpperInvariant();
        var env = new Dictionary<string, string?>
        {
            { DataFolderManager.DATAFOLDER_ENV_NAME, dataFolder },
            { portableModeEnvName, "false" },
            // Debug builds allow an insecure folder, unless it is explicitly turned off
            { Library.Common.IO.Util.AllowInsecureDatafolderEnvVar, "false" }
        };
        var previousEnv = env.Keys.ToDictionary(x => x, Environment.GetEnvironmentVariable);
        var previousTemp = TempFolder.SystemTempPath;

        try
        {
            foreach (var (key, value) in env)
                Environment.SetEnvironmentVariable(key, value);
            TempFolder.SystemTempPath = tempFolder;

            await action();
        }
        finally
        {
            TempFolder.SystemTempPath = previousTemp;
            foreach (var (key, value) in previousEnv)
                Environment.SetEnvironmentVariable(key, value);
            // Reset the override flag
            DataFolderManager.GetDataFolder(DataFolderManager.AccessMode.ProbeOnly);
        }
    }

    /// <summary>
    /// Resolves a secret from the environment, using the persistent cache
    /// </summary>
    private static async Task ResolveFromEnvironmentAsync()
    {
        const string envName = "DUPLICATI_TEST_PERSISTED_SECRET";
        Environment.SetEnvironmentVariable(envName, "secret1");
        try
        {
            var settings = new Dictionary<string, string?>
            {
                { "secret-provider", "env://" },
                { "secret-provider-cache", nameof(SecretProviderHelper.CachingLevel.Persistent) },
                { "key1", $"${envName}" }
            };

            await SecretProviderHelper.ApplySecretProviderAsync([], [], settings, null, CancellationToken.None);
            Assert.AreEqual("secret1", settings["key1"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
        }
    }

    [Test]
    [NonParallelizable]
    [Category("SecretHelper")]
    public async Task PersistedCacheIsStoredInDataFolderAsync()
    {
        using var dataFolder = new TempFolder();
        using var tempFolder = new TempFolder();

        await WithFoldersAsync(dataFolder, tempFolder, async () =>
        {
            await ResolveFromEnvironmentAsync();

            Assert.IsEmpty(Directory.GetFileSystemEntries(tempFolder));

            // Only the cache, and no left-over temporary file
            var file = Directory.GetFileSystemEntries(dataFolder).Single();
            StringAssert.IsMatch("^secret-cache-[0-9a-f]{24}\\.json\\.aes$", Path.GetFileName(file));
            if (!OperatingSystem.IsWindows())
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        });
    }

    [Test]
    [NonParallelizable]
    [Category("SecretHelper")]
    [Platform(Exclude = "Win")]
    public async Task PersistedCacheIsNotWrittenToInsecureDataFolderAsync()
    {
        using var dataFolder = new TempFolder();
        using var tempFolder = new TempFolder();
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(dataFolder, (UnixFileMode)Convert.ToInt32("755", 8));

        await WithFoldersAsync(dataFolder, tempFolder, async () =>
        {
            // The secrets are still resolved, they are just not persisted
            await ResolveFromEnvironmentAsync();

            Assert.IsEmpty(Directory.GetFileSystemEntries(tempFolder));
            Assert.IsEmpty(Directory.GetFileSystemEntries(dataFolder));
        });
    }

    [Test]
    [Category("SecretHelper")]
    [Platform(Exclude = "Win")]
    public async Task PersistedCacheReplacesLinkAsync()
    {
        using var cacheFolder = new TempFolder();
        using var otherFolder = new TempFolder();
        var target = Path.Combine(otherFolder, "target.txt");

        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";

        async Task ResolveAsync()
        {
            var cachedProvider = SecretProviderHelper.WrapWithCache("link-test", secretProvider, SecretProviderHelper.CachingLevel.Persistent, cacheFolder, "salt", null);
            await cachedProvider.InitializeAsync(new System.Uri("mock://"), CancellationToken.None);
            await cachedProvider.ResolveSecretsAsync(["key1"], CancellationToken.None);
        }

        await ResolveAsync();
        var file = Directory.GetFiles(cacheFolder).Single();

        File.WriteAllText(target, "untouched");
        File.Delete(file);
        File.CreateSymbolicLink(file, target);

        await ResolveAsync();

        Assert.AreEqual("untouched", File.ReadAllText(target));
        Assert.IsNull(new FileInfo(file).LinkTarget);
    }

    private class LogCapture : ILogDestination
    {
        public List<string> Messages { get; } = new();

        public void WriteMessage(LogEntry entry)
        {
            Messages.Add(entry.AsString(true));
        }
    }

    [Test]
    [Category("SecretHelper")]
    public async Task ReplaceWarnsOnPartialMatchesAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";
        secretProvider.Secrets["key2"] = "secret2";

        var settings = new Dictionary<string, string?>
        {
            {"key1", "value1"},
            {"key2", "$key)3"},
        };

        var argsSys = new[] {
            new System.Uri("test://host?pass=$key2&user=$key)4&other=123"),
        };

        var argsInternal = new[] {
            new Library.Utility.RelaxedUri("test://host?pass=$key2&user=$key)5&other=123"),
        };

        var logCapture = new LogCapture();
        using var _ = Log.StartScope(logCapture, LogMessageType.Warning);
        await SecretProviderHelper.ApplySecretProviderAsync(argsSys, argsInternal, settings, secretProvider, CancellationToken.None);

        Assert.AreEqual("value1", settings["key1"]);
        Assert.AreEqual(logCapture.Messages.Count, 1);
        Assert.That(logCapture.Messages[0].Contains("Found 3 partial"));
    }

    [Test]
    [Category("SecretHelper")]
    public void GetProviderSettingsReportsDefaultsForUnwrappedProvider()
    {
        var (cachingLevel, pattern) = SecretProviderHelper.GetProviderSettings(new MockedSecretProvider());

        Assert.AreEqual(SecretProviderHelper.CachingLevel.None, cachingLevel);
        Assert.AreEqual(SecretProviderHelper.DEFAULT_PATTERN, pattern);
    }

    [Test]
    [Category("SecretHelper")]
    public void GetProviderSettingsReportsWrappedProviderSettings()
    {
        var wrapped = SecretProviderHelper.WrapWithCache("mock://", new MockedSecretProvider(), SecretProviderHelper.CachingLevel.InMemory, BASEFOLDER, "salt", "%");

        var (cachingLevel, pattern) = SecretProviderHelper.GetProviderSettings(wrapped);

        Assert.AreEqual("mock", wrapped.Key);
        Assert.AreEqual(SecretProviderHelper.CachingLevel.InMemory, cachingLevel);
        Assert.AreEqual("%", pattern);
    }

    /// <summary>
    /// The additional destinations of a job are inside one option, as JSON. A secret named
    /// in the url or the options of a destination has to be replaced there as well, or the
    /// name itself is sent to the backend as the credential.
    /// </summary>
    [Test]
    [Category("SecretHelper")]
    public async Task RemoteSyncConfigSecretsAreReplacedAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret 1&=";
        secretProvider.Secrets["key2"] = "secret2";
        secretProvider.Secrets["key3"] = "secret3";

        var config = @"{""sync-on-warnings"": false, ""destinations"": [
            {""url"": ""test://host/path?auth-password=$key1&other=123"", ""mode"": ""interval"", ""interval"": ""1h"",
             ""dst-options"": [""--token=$key2"", ""plain=value"", ""partial=$key2x-y z"", ""flag""], ""Global-Options"": [""shared=$key3""]},
            {""URL"": ""test://second/?auth-username=$key2""},
            {""url"": ""test://third/?auth-username=user""}
        ]}";

        var resolved = await RemoteSyncConfig.ResolveSecretsAsync(config, secretProvider, SecretProviderHelper.DEFAULT_PATTERN, CancellationToken.None);
        Assert.IsNotNull(resolved);

        var parsed = RemoteSyncConfig.Parse(new Options(new Dictionary<string, string?> { ["remote-sync-json-config"] = resolved }), null, true);
        Assert.IsNotNull(parsed);
        Assert.IsFalse(parsed!.SyncOnWarnings);
        Assert.AreEqual(3, parsed.Destinations.Count);

        var first = parsed.Destinations[0];
        var firstUrl = new Library.Utility.RelaxedUri(first.Target.Url);
        Assert.AreEqual("secret 1&=", firstUrl.QueryParameters["auth-password"]);
        Assert.AreEqual("123", firstUrl.QueryParameters["other"]);
        Assert.AreEqual(RemoteSyncTriggerMode.Interval, first.Mode);
        Assert.AreEqual("secret2", first.Target.Options["token"]);
        Assert.AreEqual("value", first.Target.Options["plain"]);
        Assert.AreEqual("$key2x-y z", first.Target.Options["partial"]);
        Assert.IsNull(first.Target.Options["flag"]);
        Assert.AreEqual("secret3", first.Target.Options["shared"]);

        Assert.AreEqual("secret2", new Library.Utility.RelaxedUri(parsed.Destinations[1].Target.Url).QueryParameters["auth-username"]);
        Assert.AreEqual("test://third/?auth-username=user", parsed.Destinations[2].Target.Url);
    }

    /// <summary>
    /// The configuration can be the path of a file. The file is left alone; the option
    /// gets the content with the secrets in place.
    /// </summary>
    [Test]
    [Category("SecretHelper")]
    public async Task RemoteSyncConfigSecretsAreReplacedFromFileAsync()
    {
        var secretProvider = new MockedSecretProvider();
        secretProvider.Secrets["key1"] = "secret1";

        var content = @"{""destinations"": [{""url"": ""test://host/?auth-password=${key1}""}]}";
        var file = System.IO.Path.Combine(BASEFOLDER, "remote-sync-secrets.json");
        System.IO.File.WriteAllText(file, content);

        var resolved = await RemoteSyncConfig.ResolveSecretsAsync(file, secretProvider, "${}", CancellationToken.None);

        Assert.IsNotNull(resolved);
        StringAssert.Contains("auth-password=secret1", resolved!);
        Assert.AreEqual(content, System.IO.File.ReadAllText(file));
    }

    /// <summary>
    /// A configuration without secrets, or one that cannot be read, is not touched, so a
    /// file path stays a file path and the problem is reported where it is parsed.
    /// </summary>
    [TestCase(@"{""destinations"": [{""url"": ""test://host/?auth-password=plain"", ""dst-options"": [""a=b""]}]}")]
    [TestCase(@"{""destinations"": [{""url"": ""test://host/path""}]}")]
    [TestCase(@"{""destinations"": ""none""}")]
    [TestCase(@"{""destinations"": [")]
    [TestCase("")]
    [Category("SecretHelper")]
    public async Task RemoteSyncConfigWithoutSecretsIsNotChangedAsync(string config)
    {
        Assert.IsNull(await RemoteSyncConfig.ResolveSecretsAsync(config, new MockedSecretProvider(), SecretProviderHelper.DEFAULT_PATTERN, CancellationToken.None));
    }

}
