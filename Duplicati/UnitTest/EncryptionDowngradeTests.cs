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
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Someone who can write to the destination, but does not know the passphrase, must not be able to have
/// their own files used in place of the encrypted ones. The name of a remote file decides how it is decrypted,
/// so a file named as unencrypted, or as made by gpg, has to be refused unless it was protected by the passphrase.
/// The tests with gpg use a real one, and are skipped where none is installed.
/// </summary>
[Category("Encryption")]
public class EncryptionDowngradeTests : BasicSetupHelper
{
    private const string Passphrase = "the-backup-passphrase";
    private const string Recipient = "victim@example.invalid";
    private const string Original = "original";
    private const string Planted = "planted";

    /// <summary>
    /// How the planted files are made
    /// </summary>
    public enum Plant
    {
        /// <summary>Not encrypted, and named so</summary>
        Zip,
        /// <summary>Not encrypted, but in the format of gpg</summary>
        GpgStored,
        /// <summary>Encrypted to a public key</summary>
        GpgPublicKey
    }

    private string m_gpg = "";
    private string m_home = "";
    private string? m_previousHome;

    private static byte[] Run(string program, string arguments, byte[] input)
    {
        var (exitCode, output, error) = GPGPassphraseLineEndingTests.Run(program, arguments, input);
        Assert.That(exitCode, Is.EqualTo(0), error);
        return output;
    }

    /// <summary>
    /// Finds gpg and gives it an empty home, with a key pair that has no passphrase
    /// </summary>
    private void UseGpg(bool withKey)
    {
        m_gpg = GPGPassphraseLineEndingTests.FindGpg() ?? "";
        if (string.IsNullOrEmpty(m_gpg))
            Assert.Ignore("No gpg is installed");

        // A short path, as the agent socket in it has a length limit
        m_home = Path.Combine(Path.GetTempPath(), "dd" + Path.GetRandomFileName()[..6]);
        Directory.CreateDirectory(m_home);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(m_home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // The gpg of Git for Windows reads POSIX paths, so its home is given as one
        m_previousHome = Environment.GetEnvironmentVariable("GNUPGHOME");
        Environment.SetEnvironmentVariable("GNUPGHOME", m_gpg.Contains(@"\usr\bin\", StringComparison.OrdinalIgnoreCase)
            ? "/" + char.ToLowerInvariant(m_home[0]) + m_home[2..].Replace('\\', '/')
            : m_home);

        if (withKey)
        {
            Run(m_gpg, $"--batch --pinentry-mode loopback --passphrase \"\" --quick-gen-key {Recipient} rsa2048 default never", []);
            var fingerprint = Encoding.UTF8.GetString(Run(m_gpg, "--batch --with-colons --list-secret-keys", []))
                .Split('\n').First(x => x.StartsWith("fpr:", StringComparison.Ordinal)).Split(':')[9];
            Run(m_gpg, $"--batch --pinentry-mode loopback --passphrase \"\" --quick-add-key {fingerprint} rsa2048 encr never", []);
        }
    }

    [TearDown]
    public void GpgTearDown()
    {
        if (string.IsNullOrEmpty(m_home))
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
        m_home = "";
    }

    private Dictionary<string, string?> Options(Dictionary<string, string?>? extra = null)
    {
        var options = TestOptions;
        options["passphrase"] = Passphrase;
        options["restore-path"] = RESTOREFOLDER;
        options["number-of-retries"] = "0";
        foreach (var o in extra ?? [])
            options[o.Key] = o.Value;
        return options;
    }

    private Controller Open(Dictionary<string, string?> options)
        => new Controller("file://" + TARGETFOLDER, options, null);

    private string Restored(string name)
        => string.Join(",", Directory.GetFiles(RESTOREFOLDER, name, SearchOption.AllDirectories).Select(File.ReadAllText));

    /// <summary>
    /// Makes an AES encrypted backup, and places a newer backup made without its passphrase next to it
    /// </summary>
    private async Task MakeBackupAndPlant(Plant plant)
    {
        if (plant != Plant.Zip)
            UseGpg(withKey: plant == Plant.GpgPublicKey);

        using var other = new TempFolder();
        var source = Path.Combine(DATAFOLDER, "file.txt");
        var control = Path.Combine(other, "control.txt");
        File.WriteAllText(source, Original);
        File.WriteAllText(control, Original);
        using (var c = Open(Options(new() { ["control-files"] = control })))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // The names have the time in seconds, and the planted files must be the newest
        await Task.Delay(TimeSpan.FromSeconds(2));

        var target = Path.Combine(other, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(source, Planted);
        File.WriteAllText(control, Planted);
        var options = Options(new() { ["control-files"] = control, ["dbpath"] = Path.Combine(other, "other.sqlite"), ["passphrase"] = "unrelated" });
        if (plant == Plant.Zip)
        {
            options.Remove("passphrase");
            options["no-encryption"] = "true";
        }
        else
        {
            options["encryption-module"] = "gpg";
            options[GPGEncryption.COMMANDLINE_OPTIONS_PATH] = m_gpg;
            options["gpg-encryption-command"] = plant == Plant.GpgStored ? "--store" : $"--trust-model always --recipient {Recipient} --encrypt";
        }

        using (var c = new Controller("file://" + target, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        foreach (var file in Directory.GetFiles(target))
            File.Copy(file, Path.Combine(TARGETFOLDER, Path.GetFileName(file)));
    }

    [Test]
    public async Task DirectRestoreRefusesPlantedFiles([Values] Plant plant)
    {
        await MakeBackupAndPlant(plant);

        using (var c = Open(Options(new() { ["no-local-db"] = "true" })))
            Assert.That(async () => await c.RestoreAsync(["*"]), Throws.Exception);

        Assert.That(Restored("file.txt"), Is.Empty);
    }

    [Test]
    public async Task RecreateRefusesPlantedFiles([Values] Plant plant)
    {
        await MakeBackupAndPlant(plant);
        File.Delete(DBFILE);

        using (var c = Open(Options()))
            Assert.That(async () => await c.RepairAsync(), Throws.Exception);
    }

    /// <summary>
    /// Outside the tests a filelist that cannot be read is skipped, so the original version is still there
    /// </summary>
    [Test]
    public async Task RecreateSkipsPlantedGpgFilesAndKeepsTheOriginal()
    {
        await MakeBackupAndPlant(Plant.GpgStored);
        File.Delete(DBFILE);

        var options = Options(new() { ["unittest-mode"] = "false" });
        using (var c = Open(options))
            Assert.That((await c.RepairAsync()).Warnings, Is.Not.Empty);
        using (var c = Open(Options(new() { ["no-backend-verification"] = "true" })))
            await c.RestoreAsync(["*"]);

        Assert.That(Restored("file.txt"), Is.EqualTo(Original));
    }

    [Test]
    public async Task ListingWithoutADatabaseRefusesPlantedFiles([Values] Plant plant)
    {
        await MakeBackupAndPlant(plant);

        using var c = Open(Options(new() { ["no-local-db"] = "true" }));
        Assert.That(async () => await c.ListAsync(["*"], null), Throws.InstanceOf<CryptographicException>());
    }

    /// <summary>
    /// The planted fileset is the newest, but cannot be used, so the next one is
    /// </summary>
    [Test]
    public async Task ControlFilesAreNotThePlantedOnes([Values] Plant plant, [Values] bool withDatabase)
    {
        await MakeBackupAndPlant(plant);
        if (!withDatabase)
            File.Delete(DBFILE);

        using (var c = Open(Options()))
            await c.RestoreControlFilesAsync(["*"]);
        Assert.That(Restored("control.txt"), Is.EqualTo(Original));
    }

    /// <summary>
    /// A destination can have both kinds of volumes on purpose. The option accepts that, also when the
    /// database is made again, and the backup goes on being encrypted
    /// </summary>
    [Test]
    public async Task AMixedDestinationIsReadWithTheOption()
    {
        await MakeBackupAndPlant(Plant.Zip);
        var mixed = new Dictionary<string, string?> { ["allow-unencrypted-volumes"] = "true" };

        foreach (var (version, expected) in new[] { ("0", Planted), ("1", Original) })
        {
            using (var c = Open(Options(new(mixed) { ["no-local-db"] = "true", ["version"] = version, ["overwrite"] = "true" })))
                TestUtils.AssertResults(await c.RestoreAsync(["*"]));
            Assert.That(Restored("file.txt"), Is.EqualTo(expected));
        }

        File.Delete(DBFILE);
        using (var c = Open(Options(mixed)))
            TestUtils.AssertResults(await c.RepairAsync());

        var before = Directory.GetFiles(TARGETFOLDER);
        File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "continued");
        using (var c = Open(Options(mixed)))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        Assert.That(Directory.GetFiles(TARGETFOLDER).Except(before), Is.Not.Empty.And.All.EndsWith(".aes"));
    }

    /// <summary>
    /// Duplicati itself places files that are not encrypted next to an encrypted backup: the parity files and the
    /// list of the remote files. They are not volumes, so they must neither be refused nor warned about
    /// </summary>
    [Test]
    public async Task ParityAndVerificationFilesAreNotRefused()
    {
        using var controlFolder = new TempFolder();
        var control = Path.Combine(controlFolder, "control.txt");
        File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), Original);
        File.WriteAllText(control, Original);
        using (var c = Open(Options(new() { ["control-files"] = control, ["upload-verification-file"] = "true" })))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // The parity files are not read here, so the par2 program is not needed to make them
        foreach (var file in Directory.GetFiles(TARGETFOLDER, "*.aes").Where(x => !x.Contains(".dindex.")))
            File.WriteAllBytes(file + ".par2", [.. "PAR2\0PKT"u8, .. new byte[1000]]);
        Assert.That(Directory.GetFiles(TARGETFOLDER, "*.par2"), Has.Length.EqualTo(2));
        Assert.That(File.ReadAllText(Path.Combine(TARGETFOLDER, "duplicati-verification.json")), Does.StartWith("["), "The list is not encrypted");

        // With the database
        using (var c = Open(Options()))
            TestUtils.AssertResults(await c.RestoreControlFilesAsync(["*"]));
        Assert.That(Restored("control.txt"), Is.EqualTo(Original));
        using (var c = Open(Options()))
            TestUtils.AssertResults(await c.TestAsync(long.MaxValue));

        // Without it
        using (var c = Open(Options(new() { ["no-local-db"] = "true" })))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));
        Assert.That(Restored("file.txt"), Is.EqualTo(Original));
        using (var c = Open(Options(new() { ["no-local-db"] = "true" })))
            TestUtils.AssertResults(await c.ListAsync(["*"], null));

        File.Delete(DBFILE);
        using (var c = Open(Options()))
            TestUtils.AssertResults(await c.RepairAsync());
        using (var c = Open(Options(new() { ["upload-verification-file"] = "true" })))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
    }

    /// <summary>
    /// The encryption module of a backup can be changed, so the files of the previous one are still read
    /// </summary>
    [Test]
    public async Task ABackupChangedFromGpgToAesIsRead()
    {
        UseGpg(withKey: false);
        var source = Path.Combine(DATAFOLDER, "file.txt");
        File.WriteAllText(source, "first");
        using (var c = Open(Options(new() { ["encryption-module"] = "gpg", [GPGEncryption.COMMANDLINE_OPTIONS_PATH] = m_gpg })))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        await Task.Delay(TimeSpan.FromSeconds(2));
        // The path to gpg is reported as unsupported, as the backup no longer uses it
        var gpgPath = new Dictionary<string, string?> { [GPGEncryption.COMMANDLINE_OPTIONS_PATH] = m_gpg };
        File.WriteAllText(source, "second");
        using (var c = Open(Options(gpgPath)))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]), "UnsupportedOption");

        File.Delete(DBFILE);
        using (var c = Open(Options(gpgPath)))
            TestUtils.AssertResults(await c.RepairAsync(), "UnsupportedOption");
        using (var c = Open(Options(new() { [GPGEncryption.COMMANDLINE_OPTIONS_PATH] = m_gpg, ["version"] = "1" })))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]), "UnsupportedOption");
        Assert.That(Restored("file.txt"), Is.EqualTo("first"));
    }

    private GPGEncryption Module(Dictionary<string, string?>? extra = null)
    {
        var options = new Dictionary<string, string?> { [GPGEncryption.COMMANDLINE_OPTIONS_PATH] = m_gpg };
        foreach (var o in extra ?? [])
            options[o.Key] = o.Value;
        return new GPGEncryption(Passphrase, options);
    }

    private static byte[] Decrypt(GPGEncryption module, byte[] data)
    {
        var output = new MemoryStream();
        module.Decrypt(new MemoryStream(data), output);
        return output.ToArray();
    }

    /// <summary>
    /// gpg passes data that is not encrypted through and exits with 0, also when it is next to an encrypted message
    /// </summary>
    [Test]
    public void GpgRefusesDataThatIsNotEncrypted()
    {
        UseGpg(withKey: false);
        using var module = Module();
        var genuine = new MemoryStream();
        module.Encrypt(new MemoryStream(Encoding.UTF8.GetBytes(Original)), genuine);
        var stored = Run(m_gpg, "--batch --store", Encoding.UTF8.GetBytes(Planted));

        Assert.Multiple(() =>
        {
            Assert.That(Encoding.UTF8.GetString(Decrypt(module, genuine.ToArray())), Is.EqualTo(Original));
            Assert.That(() => Decrypt(module, stored), Throws.InstanceOf<CryptographicException>());
            Assert.That(() => Decrypt(module, [.. stored, .. genuine.ToArray()]), Throws.InstanceOf<CryptographicException>());
            Assert.That(() => Decrypt(module, [.. genuine.ToArray(), .. stored]), Throws.InstanceOf<CryptographicException>());
        });
    }

    /// <summary>
    /// Anyone can encrypt to a public key, so such a file is only read when the backup uses gpg, or has options for it
    /// </summary>
    [Test]
    public void APublicKeyFileIsOnlyReadWhenExpected()
    {
        UseGpg(withKey: true);
        var encrypted = Run(m_gpg, $"--batch --trust-model always --recipient {Recipient} --encrypt", Encoding.UTF8.GetBytes(Planted));

        Assert.Multiple(() =>
        {
            Assert.That(() => Decrypt(Module(new() { ["encryption-module"] = "aes" }), encrypted), Throws.InstanceOf<CryptographicException>().With.Message.Contains("--encryption-module=gpg"));
            Assert.That(Encoding.UTF8.GetString(Decrypt(Module(new() { ["encryption-module"] = "gpg" }), encrypted)), Is.EqualTo(Planted));
            Assert.That(Encoding.UTF8.GetString(Decrypt(Module(new() { ["encryption-module"] = "aes", ["gpg-encryption-recipient"] = Recipient }), encrypted)), Is.EqualTo(Planted));
        });
    }
}
