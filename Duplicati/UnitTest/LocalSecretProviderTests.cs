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
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.SecretProvider;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the secret providers that read from the local machine
/// </summary>
[TestFixture]
[Category("SecretProviders")]
public class LocalSecretProviderTests
{
    /// <summary>
    /// Names of environment variables only differ by case on Linux and macOS, such as http_proxy and HTTP_PROXY
    /// </summary>
    [Test]
    [Platform(Exclude = "Win")]
    public async Task EnvironmentVariablesThatOnlyDifferByCase()
    {
        const string lower = "duplicati_test_secret";
        var upper = lower.ToUpperInvariant();
        try
        {
            Environment.SetEnvironmentVariable(lower, "l");
            Environment.SetEnvironmentVariable(upper, "u");
            Environment.SetEnvironmentVariable(lower + "_other", "o");

            var provider = new EnvironmentSecretProvider();
            await provider.InitializeAsync(new Uri("env://"), CancellationToken.None);
            var values = await provider.ResolveSecretsAsync([lower, upper, upper + "_OTHER"], CancellationToken.None);
            Assert.That(values[lower], Is.EqualTo("l"));
            Assert.That(values[upper], Is.EqualTo("u"));
            Assert.That(values[upper + "_OTHER"], Is.EqualTo("o"));
        }
        finally
        {
            foreach (var name in new[] { lower, upper, lower + "_other" })
                Environment.SetEnvironmentVariable(name, null);
        }
    }

    /// <summary>
    /// A value that could not be written is not reported as stored, and can be stored later
    /// </summary>
    [Test]
    public async Task FileSecretIsNotKeptWhenWritingFails()
    {
        using var folder = new Library.Utility.TempFolder();
        var file = Path.Combine(folder, "secrets.json.aes");
        await CreateSecretFile(file);

        var config = new Uri(new Uri(file).AbsoluteUri + "?passphrase=test1234");
        var provider = new FileSecretProvider();
        await provider.InitializeAsync(config, CancellationToken.None);

        // A folder in place of the file makes the write fail on all systems
        File.Delete(file);
        Directory.CreateDirectory(file);
        Assert.That(async () => await provider.SetSecretAsync("new", "2", false, CancellationToken.None), Throws.InstanceOf<IOException>());
        Assert.That(Directory.GetFileSystemEntries(folder), Is.EqualTo(new[] { file }));
        Directory.Delete(file);

        Assert.That(async () => await provider.ResolveSecretsAsync(["new"], CancellationToken.None), Throws.TypeOf<UserInformationException>());
        await provider.SetSecretAsync("new", "2", false, CancellationToken.None);

        provider = new FileSecretProvider();
        await provider.InitializeAsync(config, CancellationToken.None);
        var values = await provider.ResolveSecretsAsync(["old", "new"], CancellationToken.None);
        Assert.That(values["old"], Is.EqualTo("1"));
        Assert.That(values["new"], Is.EqualTo("2"));
    }

    /// <summary>
    /// Creates an encrypted secret file
    /// </summary>
    /// <param name="file">The path of the file to create</param>
    /// <returns>An awaitable task</returns>
    private static async Task CreateSecretFile(string file)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes("""{"old":"1"}"""));
        using var target = File.Create(file);
        await SharpAESCrypt.AESCrypt.EncryptAsync("test1234", source, target);
    }

    /// <summary>
    /// Reads the secrets from a file with a new provider
    /// </summary>
    /// <param name="file">The path of the file to read</param>
    /// <param name="keys">The keys to read</param>
    /// <returns>The values of the keys</returns>
    private static async Task<System.Collections.Generic.Dictionary<string, string>> ReadSecretFile(string file, string[] keys)
    {
        var provider = new FileSecretProvider();
        await provider.InitializeAsync(new Uri(new Uri(file).AbsoluteUri + "?passphrase=test1234"), CancellationToken.None);
        return await provider.ResolveSecretsAsync(keys, CancellationToken.None);
    }

    /// <summary>
    /// Writing a secret replaces the file, which must not change a link to it or who can read it
    /// </summary>
    [Test]
    [Platform(Exclude = "Win")]
    public async Task FileSecretKeepsLinkAndPermissions()
    {
        using var folder = new Library.Utility.TempFolder();
        var file = Path.Combine(folder, "secrets.json.aes");
        var link = Path.Combine(folder, "link.aes");
        await CreateSecretFile(file);
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(file, mode);
        File.CreateSymbolicLink(link, file);

        var provider = new FileSecretProvider();
        await provider.InitializeAsync(new Uri(new Uri(link).AbsoluteUri + "?passphrase=test1234"), CancellationToken.None);
        await provider.SetSecretAsync("new", "2", false, CancellationToken.None);

        Assert.That(new FileInfo(link).LinkTarget, Is.EqualTo(file));
        Assert.That(new FileInfo(file).LinkTarget, Is.Null);
        Assert.That(File.GetUnixFileMode(file), Is.EqualTo(mode));
        Assert.That(Directory.GetFileSystemEntries(folder), Is.EquivalentTo(new[] { file, link }));

        var values = await ReadSecretFile(file, ["old", "new"]);
        Assert.That(values["old"], Is.EqualTo("1"));
        Assert.That(values["new"], Is.EqualTo("2"));
    }

    /// <summary>
    /// A secret can be written to a file in a folder where new files cannot be created
    /// </summary>
    [Test]
    [Platform(Exclude = "Win")]
    public async Task FileSecretInFolderWithoutWriteAccess()
    {
        using var folder = new Library.Utility.TempFolder();
        var file = Path.Combine(folder, "secrets.json.aes");
        await CreateSecretFile(file);

        var provider = new FileSecretProvider();
        await provider.InitializeAsync(new Uri(new Uri(file).AbsoluteUri + "?passphrase=test1234"), CancellationToken.None);

        var mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await provider.SetSecretAsync("new", "2", false, CancellationToken.None);
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }

        var values = await ReadSecretFile(file, ["old", "new"]);
        Assert.That(values["old"], Is.EqualTo("1"));
        Assert.That(values["new"], Is.EqualTo("2"));
    }
}
