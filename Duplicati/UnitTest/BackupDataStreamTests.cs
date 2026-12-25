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
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using Duplicati.Library.Snapshots.Windows;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the stream that reads a file when the backupread-policy option is used
/// </summary>
[TestFixture]
[Category("Border")]
public class BackupDataStreamTests : BasicSetupHelper
{
    [SetUp]
    public void OnlyOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Ignore("The backup privilege is Windows-only.");
    }

    // The stream reads 64 KiB at a time
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(64 * 1024 - 20)]
    [TestCase(64 * 1024)]
    [TestCase(300_001)]
    public void ReadsTheContentsOfAFile(int size)
    {
        var data = new byte[size];
        new Random(42).NextBytes(data);
        var path = Path.Combine(DATAFOLDER, "file.bin");
        File.WriteAllBytes(path, data);
        // The contents of other streams are not part of the file
        File.WriteAllText(path + ":other", "not the contents");

        using var stream = WindowsShimLoader.NewBackupDataStream(path);
        Assert.That(stream.Length, Is.EqualTo(size));

        using var result = new MemoryStream();
        stream.CopyTo(result);
        Assert.That(result.ToArray(), Is.EqualTo(data));
        Assert.That(stream.Position, Is.EqualTo(size));
    }

    [Test]
    public void ReadsTheHolesOfASparseFile()
    {
        var path = Path.Combine(DATAFOLDER, "sparse.bin");
        File.WriteAllBytes(path, []);
        using (var process = Process.Start(new ProcessStartInfo("fsutil", ["sparse", "setflag", path]) { RedirectStandardOutput = true })!)
        {
            process.WaitForExit();
            Assume.That(process.ExitCode, Is.Zero, "The file system has no sparse files");
        }

        using (var file = File.OpenWrite(path))
        {
            file.Write([1, 2, 3]);
            file.Seek(1024 * 1024, SeekOrigin.Begin);
            file.Write([4, 5, 6]);
        }

        Assert.That(ReadAll(path), Is.EqualTo(File.ReadAllBytes(path)));
    }

    [Test]
    public void ReadsAnAlternateDataStream()
    {
        var path = Path.Combine(DATAFOLDER, "file.txt");
        File.WriteAllText(path, "contents");
        File.WriteAllText(path + ":other", "other contents");

        Assert.That(ReadAll(path + ":other"), Is.EqualTo("other contents"u8.ToArray()));
    }

    [Test]
    [SupportedOSPlatform("windows")]
    public void ReadsAFileThatThePermissionsDoNotAllow()
    {
        if (!PermissionHelper.HasSeBackupPrivilege())
            Assert.Ignore("The process does not have the backup privilege.");

        var path = Path.Combine(DATAFOLDER, "denied.txt");
        File.WriteAllText(path, "contents");
        var info = new FileInfo(path);
        var original = info.GetAccessControl();
        // No permissions for anyone; the owner can still put them back
        var none = new FileSecurity();
        none.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        info.SetAccessControl(none);
        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllBytes(path));
            using (WindowsShimLoader.NewSeBackupPrivilegeScope())
                Assert.That(ReadAll(path), Is.EqualTo("contents"u8.ToArray()));
        }
        finally
        {
            var restored = new FileSecurity();
            restored.SetSecurityDescriptorBinaryForm(original.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            info.SetAccessControl(restored);
        }
    }

    private static byte[] ReadAll(string path)
    {
        using var stream = WindowsShimLoader.NewBackupDataStream(path);
        using var result = new MemoryStream();
        stream.CopyTo(result);
        return result.ToArray();
    }

    [Test]
    public void AMissingFileIsReportedWithTheWindowsError()
    {
        var ex = Assert.Catch(() => WindowsShimLoader.NewBackupDataStream(Path.Combine(DATAFOLDER, "missing.bin")));
        var error = ex as System.ComponentModel.Win32Exception ?? ex?.GetBaseException() as System.ComponentModel.Win32Exception;
        Assert.That(error?.NativeErrorCode, Is.EqualTo(2));
    }

    [Test]
    public void APrivilegeTheProcessDoesNotHaveIsRefused()
    {
        // Not even an administrator has this one
        var ex = Assert.Catch(() => WindowsShimLoader.NewPrivilegeScope("CreateToken"));
        Assert.That(ex!.GetBaseException(), Is.InstanceOf<InvalidOperationException>().With.Message.EqualTo("CreateToken privilege is not available or cannot be enabled."));
    }
}
