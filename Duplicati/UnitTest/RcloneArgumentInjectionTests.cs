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
using Duplicati.Library.Main.Operation.RemoteSynchronization;
using Duplicati.Library.Main.Volumes;
using Rclone = Duplicati.Library.Backend.Rclone;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A filename from the remote storage is not trusted: it is never read as several arguments or
/// as an option by rclone, and a name with whitespace is not a volume name
/// </summary>
[TestFixture]
[Category("Backend")]
public class RcloneArgumentInjectionTests
{
    private const string InjectedName = "duplicati-20260101T000000Z.dlist.zip --log-file=pwned -vv";

    private string m_folder = "";

    [SetUp]
    public void SetUp()
    {
        m_folder = Path.Combine(Path.GetTempPath(), "duplicati-rclone-" + Path.GetRandomFileName());
        Directory.CreateDirectory(m_folder);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(m_folder, true); }
        catch { }
    }

    private string ArgumentsFile => Path.Combine(m_folder, "arguments.txt");

    /// <summary>
    /// Creates a fake rclone that writes each argument it was given on its own line
    /// </summary>
    private string CreateFakeRclone()
    {
        if (OperatingSystem.IsWindows())
            throw new IgnoreException("The fake rclone is a shell script");

        var path = Path.Combine(m_folder, "fake-rclone.sh");
        File.WriteAllText(path,
            "#!/bin/sh\n" +
            $"printf '%s\\n' \"$@\" > '{ArgumentsFile}'\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private Rclone CreateBackend(string rcloneOption)
        => new Rclone("rclone://remote/backup", new Dictionary<string, string?>
        {
            ["rclone-executable"] = CreateFakeRclone(),
            ["rclone-option"] = rcloneOption,
        });

    private string[] ReadArguments() => File.ReadAllLines(ArgumentsFile);

    [Test]
    public async Task GetKeepsANameWithSpacesAndFlagsAsOneArgumentAsync()
    {
        var target = Path.Combine(m_folder, "out file.bin");
        await CreateBackend("").GetAsync(InjectedName, target, CancellationToken.None);

        Assert.That(ReadArguments(), Is.EqualTo(new[]
        {
            "copyto",
            "remote:backup/" + InjectedName,
            "local:" + target,
            "--ask-password=false",
        }));
    }

    [Test]
    public async Task PutDeleteAndRenameKeepTheNameAsOneArgumentAsync()
    {
        var backend = CreateBackend("");
        var source = Path.Combine(m_folder, "in.bin");

        await backend.PutAsync(InjectedName, source, CancellationToken.None);
        Assert.That(ReadArguments(), Is.EqualTo(new[] { "copyto", "local:" + source, "remote:backup/" + InjectedName, "--ask-password=false" }));

        await backend.DeleteAsync(InjectedName, CancellationToken.None);
        Assert.That(ReadArguments(), Is.EqualTo(new[] { "delete", "remote:backup/" + InjectedName, "--ask-password=false" }));

        await backend.RenameAsync(InjectedName, "new name --flag", CancellationToken.None);
        Assert.That(ReadArguments(), Is.EqualTo(new[] { "moveto", "remote:backup/" + InjectedName, "remote:backup/new name --flag", "--ask-password=false" }));
    }

    [Test]
    public async Task TheRcloneOptionIsStillSplitIntoArgumentsAsync()
    {
        await CreateBackend("--transfers 4 --config \"/path with space/rclone.conf\"").DeleteAsync("file.zip", CancellationToken.None);

        Assert.That(ReadArguments(), Is.EqualTo(new[]
        {
            "delete",
            "remote:backup/file.zip",
            "--ask-password=false",
            "--transfers",
            "4",
            "--config",
            "/path with space/rclone.conf",
        }));
    }

    [Test]
    public void TheArgumentsAreNotPassedAsOneString()
    {
        var backend = new Rclone("rclone://remote/backup", new Dictionary<string, string?> { ["rclone-option"] = "--fast-list" });
        var psi = backend.BuildProcessStartInfo("rclone", ["delete", "remote:backup/" + InjectedName]);

        Assert.That(psi.Arguments, Is.Empty);
        Assert.That(psi.ArgumentList.ToArray(), Is.EqualTo(new[] { "delete", "remote:backup/" + InjectedName, "--ask-password=false", "--fast-list" }));
    }

    [TestCase("", new string[0])]
    [TestCase("   \t ", new string[0])]
    [TestCase("--a --b=c", new[] { "--a", "--b=c" })]
    [TestCase("--a  \t--b", new[] { "--a", "--b" })]
    [TestCase("--config \"C:\\Program Files\\rclone.conf\"", new[] { "--config", "C:\\Program Files\\rclone.conf" })]
    [TestCase("--config=\"a b\"", new[] { "--config=a b" })]
    [TestCase("a\\\"b", new[] { "a\"b" })]
    [TestCase("\"a\\\\\" b", new[] { "a\\", "b" })]
    [TestCase("\"a\"\"b\"", new[] { "a\"b" })]
    [TestCase("\"\"", new[] { "" })]
    public void TheRcloneOptionIsSplitByTheCommandLineRules(string options, string[] expected)
        => Assert.That(Rclone.ParseOptionTokens(options).ToArray(), Is.EqualTo(expected));

    [Test]
    public void TheRemotePathIsJoinedWithForwardSlashes()
    {
        Assert.That(Rclone.CombineRemotePath("backup", "file.zip"), Is.EqualTo("backup/file.zip"));
        Assert.That(Rclone.CombineRemotePath("backup/", "file.zip"), Is.EqualTo("backup/file.zip"));
        Assert.That(Rclone.CombineRemotePath("/", "file.zip"), Is.EqualTo("/file.zip"));
        Assert.That(Rclone.CombineRemotePath("", "file.zip"), Is.EqualTo("file.zip"));
    }

    [TestCase("/etc/passwd")]
    [TestCase("sub/file.zip")]
    [TestCase("..\\file.zip")]
    [TestCase("..")]
    [TestCase(".")]
    [TestCase("")]
    public void ANameThatLeavesTheRemoteFolderIsRejected(string name)
        => Assert.Throws<ArgumentException>(() => Rclone.CombineRemotePath("backup", name));

    [TestCase("duplicati-20260101T000000Z.dlist.zip --log-file=/tmp/pwned")]
    [TestCase("duplicati-20260101T000000Z.dlist.zip --log-file=/tmp/pwned.aes")]
    [TestCase("duplicati-b0123456789abcdef0123456789abcdef.dblock.zip\t-vv")]
    [TestCase("duplicati-b0123456789abcdef0123456789abcdef.dblock.\"zip\"")]
    [TestCase("duplicati-b0123456789abcdef0123456789abcdef.dblock.zip/x")]
    [TestCase("duplicati-b0123456789abcdef0123456789abcdef/dblock.zip")]
    [TestCase("duplicati-20260101T000000Z dlist.zip")]
    public void ANameWithWhitespaceOrFlagsIsNotAVolume(string name)
    {
        Assert.That(VolumeBase.ParseFilename(name), Is.Null);
        Assert.That(VolumeBase.ParseFilename(name, true), Is.Null);
        Assert.That(Library.Utility.FilterExpression.Matches(RemoteReplication.CreateVolumeFilter("duplicati"), "/" + name, out _), Is.False);
        Assert.That(Library.Utility.FilterExpression.Matches(RemoteReplication.CreateVolumeFilter(null), "/" + name, out _), Is.False);
    }

    [TestCase("duplicati-20260101T000000Z.dlist.zip", "zip", null)]
    [TestCase("duplicati-20260101T000000Z.dlist.zip.aes", "zip", "aes")]
    [TestCase("duplicati-b0123456789abcdef0123456789abcdef.dblock.7z.gpg", "7z", "gpg")]
    public void AnOrdinaryVolumeNameIsStillParsed(string name, string compression, string? encryption)
    {
        var parsed = VolumeBase.ParseFilename(name);
        Assert.That(parsed, Is.Not.Null);
        Assert.That(parsed!.CompressionModule, Is.EqualTo(compression));
        Assert.That(parsed.EncryptionModule, Is.EqualTo(encryption));
    }
}
