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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Duplicati.Library.Encryption;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The passphrase is given to a real gpg as gpg reads it, with LF only. Earlier versions wrote it with
/// WriteLine, which ends the line with CRLF on Windows, so gpg took the CR as part of the passphrase:
/// a volume made there could not be decrypted elsewhere, and a private key passphrase given with
/// --pinentry-mode loopback was wrong (#3533). The tests are skipped where no gpg is installed.
/// </summary>
[Category("Encryption")]
public class GPGPassphraseLineEndingTests
{
    private string m_gpg = "";
    private string m_home = "";
    private string? m_previousHome;

    /// <summary>
    /// Finds a gpg program, or returns null
    /// </summary>
    internal static string? FindGpg()
    {
        if (OperatingSystem.IsWindows())
            return new[]
            {
                @"C:\Program Files (x86)\GnuPG\bin\gpg.exe",
                @"C:\Program Files\GnuPG\bin\gpg.exe",
                @"C:\Program Files\Git\usr\bin\gpg.exe",
            }.FirstOrDefault(File.Exists);

        return new[] { "/usr/bin/gpg", "/usr/local/bin/gpg", "/opt/homebrew/bin/gpg", "/bin/gpg" }.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// The gpg of Git for Windows reads POSIX paths, so its home is given as one
    /// </summary>
    private string HomeForGpg()
        => m_gpg.Contains(@"\usr\bin\", StringComparison.OrdinalIgnoreCase)
            ? "/" + char.ToLowerInvariant(m_home[0]) + m_home[2..].Replace('\\', '/')
            : m_home;

    [SetUp]
    public void SetUp()
    {
        m_gpg = FindGpg() ?? "";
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
    }

    [TearDown]
    public void TearDown()
    {
        if (string.IsNullOrEmpty(m_gpg))
            return;

        try
        {
            var gpgconf = Path.Combine(Path.GetDirectoryName(m_gpg)!, OperatingSystem.IsWindows() ? "gpgconf.exe" : "gpgconf");
            if (File.Exists(gpgconf))
                Run(gpgconf, "--kill gpg-agent", []);
        }
        catch { }

        Environment.SetEnvironmentVariable("GNUPGHOME", m_previousHome);
        try { Directory.Delete(m_home, true); }
        catch { }
    }

    /// <summary>
    /// Runs a program with the given input, and returns its exit code, output and error output
    /// </summary>
    internal static (int ExitCode, byte[] Output, string Error) Run(string program, string arguments, byte[] input)
    {
        var psi = new ProcessStartInfo(program, arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var p = Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEndAsync();
        var stdout = new MemoryStream();
        var copy = p.StandardOutput.BaseStream.CopyToAsync(stdout);
        p.StandardInput.BaseStream.Write(input);
        p.StandardInput.Close();
        copy.Wait(TimeSpan.FromMinutes(1));
        p.WaitForExit(60_000);
        return (p.ExitCode, stdout.ToArray(), stderr.Result);
    }

    private (int ExitCode, byte[] Output, string Error) Gpg(string arguments, string passphraseLine, byte[] data)
        => Run(m_gpg, "--batch --pinentry-mode loopback --passphrase-fd 0 " + arguments, Encoding.UTF8.GetBytes(passphraseLine).Concat(data).ToArray());

    private GPGEncryption Module(string passphrase, Dictionary<string, string?>? options = null)
    {
        var all = new Dictionary<string, string?> { [GPGEncryption.COMMANDLINE_OPTIONS_PATH] = m_gpg };
        foreach (var o in options ?? [])
            all[o.Key] = o.Value;
        return new GPGEncryption(passphrase, all);
    }

    private static byte[] Data() => Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("volume data ", 1000)));

    private static byte[] Encrypt(GPGEncryption module, byte[] data)
    {
        var output = new MemoryStream();
        module.Encrypt(new MemoryStream(data), output);
        return output.ToArray();
    }

    private static byte[] Decrypt(GPGEncryption module, byte[] data)
    {
        var output = new MemoryStream();
        module.Decrypt(new MemoryStream(data), output);
        return output.ToArray();
    }

    [Test]
    public void ANewVolumeDecryptsWithThePassphraseAlone()
    {
        using var module = Module("abc");
        var encrypted = Encrypt(module, Data());

        var (exitCode, output, error) = Gpg("--decrypt", "abc\n", encrypted);

        Assert.That(exitCode, Is.EqualTo(0), error);
        Assert.That(output, Is.EqualTo(Data()));
    }

    [Test]
    public void AVolumeMadeWithTheEarlierWindowsPassphraseIsStillRead()
    {
        // What earlier versions made on Windows: the CR is part of the passphrase
        var (exitCode, encrypted, error) = Gpg("--symmetric", "abc\r\n", Data());
        Assert.That(exitCode, Is.EqualTo(0), error);

        using var module = Module("abc");
        Assert.That(Decrypt(module, encrypted), Is.EqualTo(Data()));

        // Also when the decrypted data is read as a stream
        using var stream = module.Decrypt(new MemoryStream(encrypted));
        var read = new MemoryStream();
        stream.CopyTo(read);
        Assert.That(read.ToArray(), Is.EqualTo(Data()));
    }

    [Test]
    public void TheDecryptedDataIsGoneWhenTheStreamIsDisposed()
    {
        using var module = Module("abc");
        var encrypted = Encrypt(module, Data());

        // Decrypted to a temporary file, so it can be tried again
        var stream = module.Decrypt(new MemoryStream(encrypted));
        var path = ((Duplicati.Library.Utility.TempFileStream)stream).Path;
        Assert.That(File.Exists(path), Is.True);

        stream.Dispose();
        Assert.That(File.Exists(path), Is.False, "the temporary file is deleted with the stream");
    }

    [Test]
    public void AWrongPassphraseStillFails()
    {
        var (_, encrypted, _) = Gpg("--symmetric", "abc\n", Data());

        using var module = Module("wrong");
        Assert.That(() => Decrypt(module, encrypted), Throws.InstanceOf<CryptographicException>());
    }

    [Test]
    public void APrivateKeyPassphraseIsTakenWithLoopback()
    {
        // A key pair whose private key has a passphrase, as in #3533
        var (made, _, makeError) = Gpg("--quick-gen-key \"Test <t@example.invalid>\" rsa2048 default never", "keypass\n", []);
        Assert.That(made, Is.EqualTo(0), makeError);
        var fingerprint = Encoding.UTF8.GetString(Run(m_gpg, "--batch --with-colons --list-secret-keys", []).Output)
            .Split('\n').First(x => x.StartsWith("fpr:", StringComparison.Ordinal)).Split(':')[9];
        var (added, _, addError) = Gpg($"--quick-add-key {fingerprint} rsa2048 encr never", "keypass\n", []);
        Assert.That(added, Is.EqualTo(0), addError);

        var options = new Dictionary<string, string?>
        {
            ["gpg-encryption-recipient"] = "t@example.invalid",
            ["gpg-decryption-switches"] = "--pinentry-mode loopback",
        };
        using var module = Module("keypass", options);
        var encrypted = Encrypt(module, Data());

        Assert.That(Decrypt(module, encrypted), Is.EqualTo(Data()));
    }
}
