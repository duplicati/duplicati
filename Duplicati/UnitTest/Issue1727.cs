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
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.Snapshots;
using Microsoft.Win32.SafeHandles;
using NUnit.Framework;
using Duplicati.Library.Common.IO;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests for https://github.com/duplicati/duplicati/issues/1727.
/// A reparse point of another product (a tag Windows does not know, for example of a
/// cloud sync or storage filter) is not a link. Reading it as one threw
/// UnrecognizedReparsePointException for every such entry. The tests write such a
/// reparse point directly, as the other product's filter would.
/// </summary>
[SupportedOSPlatform("windows")]
public class Issue1727 : BasicSetupHelper
{
    // A tag without the Microsoft bit, so Windows has no meaning for it
    private const uint THIRD_PARTY_TAG = 0x00001727;
    private static readonly Guid THIRD_PARTY_GUID = new("8d0a1c6e-4f43-4a51-9b6e-17271727aa01");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    /// <summary>
    /// Puts a reparse point with the third party tag on an existing file or empty folder:
    /// a REPARSE_GUID_DATA_BUFFER with the tag, the product GUID and some data
    /// </summary>
    private static void SetThirdPartyReparsePoint(string path)
    {
        var data = new byte[] { 1, 7, 2, 7 };
        var buffer = BitConverter.GetBytes(THIRD_PARTY_TAG)
            .Concat(BitConverter.GetBytes((ushort)data.Length))
            .Concat(new byte[2])
            .Concat(THIRD_PARTY_GUID.ToByteArray())
            .Concat(data)
            .ToArray();

        // GENERIC_WRITE, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS and FSCTL_SET_REPARSE_POINT
        using var handle = CreateFileW(path, 0x40000000, 0, IntPtr.Zero, 3, 0x00200000 | 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid || !DeviceIoControl(handle, 0x000900A4, buffer, buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
            Assert.Ignore($"A third party reparse point cannot be made here: {new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message}");
    }

    /// <summary>
    /// Makes the source folder with a regular file, and a file and a folder that are
    /// third party reparse points
    /// </summary>
    private (string File, string Folder) CreateSource()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Ignore("Reparse points of other products only exist on Windows");

        File.WriteAllText(Path.Combine(DATAFOLDER, "real.txt"), "hello");
        var file = Path.Combine(DATAFOLDER, "placeholder.txt");
        File.WriteAllText(file, "");
        SetThirdPartyReparsePoint(file);
        var folder = Path.Combine(DATAFOLDER, "placeholder-folder");
        Directory.CreateDirectory(folder);
        SetThirdPartyReparsePoint(folder);
        return (file, folder);
    }

    [Test]
    [Category("SymLink")]
    public void AThirdPartyReparsePointIsNotASymlink()
    {
        var (file, folder) = CreateSource();

        foreach (var path in new[] { file, folder })
        {
            Assert.That(systemIO.GetFileAttributes(new PathString(path)).HasFlag(FileAttributes.ReparsePoint), Is.True, path);
            Assert.That(systemIO.GetSymlinkTarget(new PathString(path)), Is.Null, path);
            Assert.That(systemIO.IsSymlink(path), Is.False, path);
        }
    }

    [Test]
    [Category("SymLink")]
    [TestCase(Options.SymlinkStrategy.Store)]
    [TestCase(Options.SymlinkStrategy.Follow)]
    [TestCase(Options.SymlinkStrategy.Ignore)]
    public async Task ABackupWithThirdPartyReparsePointsCompletes(Options.SymlinkStrategy symlinkPolicy)
    {
        CreateSource();

        var options = TestOptions;
        options["symlink-policy"] = symlinkPolicy.ToString();
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
        {
            var results = await c.BackupAsync([DATAFOLDER]);
            Assert.That(results.Errors, Is.Empty);
            Assert.That(results.Warnings.Concat(results.Errors), Has.None.Contains("ReparsePoint"));
        }

        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
        {
            var names = (await c.ListAsync("*")).Files.Select(x => Path.GetFileName(x.Path.TrimEnd(Path.DirectorySeparatorChar))).ToList();
            Assert.That(names, Does.Contain("real.txt"));
            // The other product's file is not stored as a symlink, so it is not listed as one either
            Assert.That(names, Does.Contain("placeholder-folder"));
        }
    }
}
