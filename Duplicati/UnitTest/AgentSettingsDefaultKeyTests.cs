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
using Duplicati.Library.Encryption;
using Duplicati.Library.Interface;
using Duplicati.Library.RemoteControl;
using NUnit.Framework;
using AgentSettings = Duplicati.Agent.Settings;

namespace Duplicati.UnitTest;

/// <summary>
/// The key for the agent settings file that is kept in the default secret provider when no passphrase is given
/// </summary>
[TestFixture]
[Category("Agent")]
public class AgentSettingsDefaultKeyTests
{
    private const string Token = "the-console-token";
    private const string DatabaseKey = "the-database-key";

    private string _folder = null!;
    private string _path = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"duplicati-agent-settings-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_folder);
        _path = Path.Combine(_folder, AgentSettings.DefaultSettingsFilename);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_folder, true); }
        catch (IOException) { }
    }

    /// <summary>
    /// Writes the settings file as it is after the machine is claimed
    /// </summary>
    private void SaveClaimed(string? key)
        => (AgentSettings.Load(_path, key) with { JWT = Token, SettingsEncryptionKey = DatabaseKey, ServerUrl = "wss://example.com" }).Save();

    [Test]
    public async Task KeyIsCreatedAndTheFileIsEncrypted()
    {
        var provider = new FakeSecretProvider(true);

        var key = await AgentSettings.GetOrCreateDefaultKeyAsync(provider, _path, CancellationToken.None);

        Assert.That(key, Is.Not.Null.And.Not.Empty);
        Assert.That(provider.Secrets[AgentSettings.DefaultKeySecretName], Is.EqualTo(key));

        SaveClaimed(key);
        var text = File.ReadAllText(_path);
        Assert.That(text, Does.Not.Contain(Token));
        Assert.That(text, Does.Not.Contain(DatabaseKey));
        Assert.That(AgentSettings.IsEncrypted(_path), Is.True);

        var loaded = AgentSettings.Load(_path, key);
        Assert.That(loaded.JWT, Is.EqualTo(Token));
        Assert.That(loaded.SettingsEncryptionKey, Is.EqualTo(DatabaseKey));
    }

    [Test]
    public async Task StoredKeyIsUsedAgain()
    {
        var provider = new FakeSecretProvider(true);
        var first = await AgentSettings.GetOrCreateDefaultKeyAsync(provider, _path, CancellationToken.None);
        SaveClaimed(first);

        var second = await AgentSettings.GetOrCreateDefaultKeyAsync(provider, _path, CancellationToken.None);

        Assert.That(second, Is.EqualTo(first));
        Assert.That(provider.SetCalls, Is.EqualTo(1));
    }

    [Test]
    public async Task PlainFileIsReadWithANewKeyAndEncryptedWhenSaved()
    {
        SaveClaimed(null);
        Assert.That(File.ReadAllText(_path), Does.Contain(Token));
        Assert.That(AgentSettings.IsEncrypted(_path), Is.False);

        var key = await AgentSettings.GetOrCreateDefaultKeyAsync(new FakeSecretProvider(true), _path, CancellationToken.None);
        Assert.That(key, Is.Not.Null);

        var loaded = AgentSettings.Load(_path, key);
        Assert.That(loaded.JWT, Is.EqualTo(Token));

        loaded.Save();
        Assert.That(File.ReadAllText(_path), Does.Not.Contain(Token));
        Assert.That(AgentSettings.Load(_path, key).JWT, Is.EqualTo(Token));
    }

    [Test]
    public async Task NoKeyIsCreatedForAFileThatIsAlreadyEncrypted()
    {
        // The file is encrypted with a passphrase, or with a key that the provider has lost
        SaveClaimed("a passphrase that is long enough");
        var provider = new FakeSecretProvider(true);

        var key = await AgentSettings.GetOrCreateDefaultKeyAsync(provider, _path, CancellationToken.None);

        Assert.That(key, Is.Null);
        Assert.That(provider.Secrets, Is.Empty);
    }

    [Test]
    public async Task NoKeyWithoutAProvider()
        => Assert.That(await AgentSettings.GetOrCreateDefaultKeyAsync(null, _path, CancellationToken.None), Is.Null);

    [Test]
    public async Task NoKeyWhenTheProviderCannotStoreOne()
    {
        var provider = new FakeSecretProvider(false);

        Assert.That(await AgentSettings.GetOrCreateDefaultKeyAsync(provider, _path, CancellationToken.None), Is.Null);
        Assert.That(provider.SetCalls, Is.EqualTo(0));
    }

    [Test]
    public async Task NoKeyWhenTheStoredKeyCannotBeReadBack()
    {
        var provider = new FakeSecretProvider(true) { DropsSecrets = true };

        Assert.That(await AgentSettings.GetOrCreateDefaultKeyAsync(provider, _path, CancellationToken.None), Is.Null);
    }

    /// <summary>
    /// A secret provider that keeps the secrets in memory, and reports a missing secret as an error
    /// </summary>
    private sealed class FakeSecretProvider(bool isSetSupported) : ISecretProvider
    {
        public Dictionary<string, string> Secrets { get; } = new();
        public int SetCalls;
        public bool DropsSecrets { get; init; }

        public string Key => "fake";
        public string DisplayName => "Fake";
        public string Description => "Fake";
        public IList<ICommandLineArgument> SupportedCommands => [];
        public bool IsSetSupported => isSetSupported;
        public Task InitializeAsync(Uri config, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> IsSupported(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<Dictionary<string, string>> ResolveSecretsAsync(IEnumerable<string> keys, CancellationToken cancellationToken)
            => Task.FromResult(keys.ToDictionary(x => x, x => Secrets.TryGetValue(x, out var value) ? value : throw new KeyNotFoundException(x)));

        public Task SetSecretAsync(string key, string value, bool overwrite, CancellationToken cancellationToken)
        {
            SetCalls++;
            if (!isSetSupported)
                throw new NotSupportedException();
            if (!overwrite && Secrets.ContainsKey(key))
                throw new InvalidOperationException("The secret exists");
            if (!DropsSecrets)
                Secrets[key] = value;
            return Task.CompletedTask;
        }
    }
}
