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
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Duplicati.Library.Encryption;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A backup encrypted to a public key is decrypted with the private key, whose passphrase is not the
/// passphrase of the backup. Giving it as the job passphrase made the local database record a changed
/// passphrase, so the job could not be used again after recreating the database (#3533). The passphrase
/// of the private key is given with --gpg-decryption-passphrase instead. The tests use a real gpg and
/// are skipped where none is installed.
/// </summary>
[Category("Encryption")]
public class GPGDecryptionPassphraseTests : BasicSetupHelper
{
    private const string Recipient = "t@example.invalid";
    private const string KeyPassphrase = "keypass";
    private const string BackupPassphrase = "unused";

    private string m_gpg = "";
    private string m_home = "";
    private string? m_previousHome;

    /// <summary>
    /// The gpg of Git for Windows reads POSIX paths, so its home is given as one
    /// </summary>
    private string HomeForGpg()
        => m_gpg.Contains(@"\usr\bin\", StringComparison.OrdinalIgnoreCase)
            ? "/" + char.ToLowerInvariant(m_home[0]) + m_home[2..].Replace('\\', '/')
            : m_home;

    private (int ExitCode, byte[] Output, string Error) Gpg(string arguments, string passphrase)
        => GPGPassphraseLineEndingTests.Run(m_gpg, "--batch --pinentry-mode loopback --passphrase-fd 0 " + arguments, Encoding.UTF8.GetBytes(passphrase + "\n"));

    [SetUp]
    public void GpgSetUp()
    {
        m_gpg = GPGPassphraseLineEndingTests.FindGpg() ?? "";
        if (string.IsNullOrEmpty(m_gpg))
            Assert.Ignore("No gpg is installed");

        // A short path, as the agent socket in it has a length limit
        m_home = Path.Combine(Path.GetTempPath(), "dg" + Path.GetRandomFileName()[..6]);
        Directory.CreateDirectory(m_home);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(m_home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // No passphrase is kept, and no dialog asks for one, as when Duplicati runs as a service
        File.WriteAllText(Path.Combine(m_home, "gpg-agent.conf"), "default-cache-ttl 0\nmax-cache-ttl 0\nallow-loopback-pinentry\npinentry-program /nonexistent/pinentry\n");

        m_previousHome = Environment.GetEnvironmentVariable("GNUPGHOME");
        Environment.SetEnvironmentVariable("GNUPGHOME", HomeForGpg());

        // A key pair whose private key has a passphrase, as in #3533
        var (made, _, makeError) = Gpg($"--quick-gen-key \"Test <{Recipient}>\" rsa2048 default never", KeyPassphrase);
        Assert.That(made, Is.EqualTo(0), makeError);
        var fingerprint = Encoding.UTF8.GetString(GPGPassphraseLineEndingTests.Run(m_gpg, "--batch --with-colons --list-secret-keys", []).Output)
            .Split('\n').First(x => x.StartsWith("fpr:", StringComparison.Ordinal)).Split(':')[9];
        var (added, _, addError) = Gpg($"--quick-add-key {fingerprint} rsa2048 encr never", KeyPassphrase);
        Assert.That(added, Is.EqualTo(0), addError);
    }

    [TearDown]
    public void GpgTearDown()
    {
        if (string.IsNullOrEmpty(m_gpg))
            return;

        try
        {
            var gpgconf = Path.Combine(Path.GetDirectoryName(m_gpg)!, OperatingSystem.IsWindows() ? "gpgconf.exe" : "gpgconf");
            if (File.Exists(gpgconf))
                GPGPassphraseLineEndingTests.Run(gpgconf, "--kill gpg-agent", []);
        }
        catch { }

        Environment.SetEnvironmentVariable("GNUPGHOME", m_previousHome);
        try { Directory.Delete(m_home, true); }
        catch { }
    }

    private Dictionary<string, string?> ModuleOptions(Dictionary<string, string?> extra)
    {
        var options = new Dictionary<string, string?>
        {
            [GPGEncryption.COMMANDLINE_OPTIONS_PATH] = m_gpg,
            ["gpg-encryption-recipient"] = Recipient,
        };
        foreach (var o in extra)
            options[o.Key] = o.Value;
        return options;
    }

    private static byte[] Data() => Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("volume data ", 1000)));

    [Test]
    public void ThePrivateKeyIsUnlockedWithTheDecryptionPassphrase()
    {
        // No --pinentry-mode loopback is given: the option adds it
        using var module = new GPGEncryption(BackupPassphrase, ModuleOptions(new() { [GPGEncryption.COMMANDLINE_OPTIONS_DECRYPTION_PASSPHRASE] = KeyPassphrase }));

        var encrypted = new MemoryStream();
        module.Encrypt(new MemoryStream(Data()), encrypted);

        var decrypted = new MemoryStream();
        module.Decrypt(new MemoryStream(encrypted.ToArray()), decrypted);
        Assert.That(decrypted.ToArray(), Is.EqualTo(Data()));

        // Also when the decrypted data is read as a stream
        using var stream = module.Decrypt(new MemoryStream(encrypted.ToArray()));
        var read = new MemoryStream();
        stream.CopyTo(read);
        Assert.That(read.ToArray(), Is.EqualTo(Data()));
    }

    [Test]
    public void WithoutItThePassphraseOfTheBackupIsUsed()
    {
        using var module = new GPGEncryption(BackupPassphrase, ModuleOptions(new() { ["gpg-decryption-switches"] = "--pinentry-mode loopback" }));

        var encrypted = new MemoryStream();
        module.Encrypt(new MemoryStream(Data()), encrypted);

        Assert.That(() => module.Decrypt(new MemoryStream(encrypted.ToArray()), new MemoryStream()), Throws.InstanceOf<CryptographicException>());
    }

    [Test]
    public async Task ABackupIsRecreatedAndUsedAgainWithoutChangingItsPassphrase()
    {
        var options = TestOptions;
        options["passphrase"] = BackupPassphrase;
        options["encryption-module"] = "gpg";
        foreach (var o in ModuleOptions(new() { [GPGEncryption.COMMANDLINE_OPTIONS_DECRYPTION_PASSPHRASE] = KeyPassphrase }))
            options[o.Key] = o.Value;

        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "first version");
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // The local database is lost and made again from the backup, which decrypts the dlist files
        File.Delete(DBFILE);
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.RepairAsync());

        // The job goes on with the same options: the passphrase of the backup did not change
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "second version");
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        var restoreFolder = Path.Combine(RESTOREFOLDER, "restored");
        options["restore-path"] = restoreFolder;
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.RestoreAsync([Path.Combine(DATAFOLDER, "a.txt")]));
        Assert.That(File.ReadAllText(Path.Combine(restoreFolder, "a.txt")), Is.EqualTo("second version"));
    }
}
