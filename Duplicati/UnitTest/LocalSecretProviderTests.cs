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
        using (var source = new MemoryStream(Encoding.UTF8.GetBytes("""{"old":"1"}""")))
        using (var target = File.Create(file))
            await SharpAESCrypt.AESCrypt.EncryptAsync("test1234", source, target);

        var config = new Uri(new Uri(file).AbsoluteUri + "?passphrase=test1234");
        var provider = new FileSecretProvider();
        await provider.InitializeAsync(config, CancellationToken.None);

        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.That(async () => await provider.SetSecretAsync("new", "2", false, CancellationToken.None), Throws.InstanceOf<IOException>());

        Assert.That(async () => await provider.ResolveSecretsAsync(["new"], CancellationToken.None), Throws.TypeOf<UserInformationException>());
        await provider.SetSecretAsync("new", "2", false, CancellationToken.None);

        provider = new FileSecretProvider();
        await provider.InitializeAsync(config, CancellationToken.None);
        var values = await provider.ResolveSecretsAsync(["old", "new"], CancellationToken.None);
        Assert.That(values["old"], Is.EqualTo("1"));
        Assert.That(values["new"], Is.EqualTo("2"));
    }
}
