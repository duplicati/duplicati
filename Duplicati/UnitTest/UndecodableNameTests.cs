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
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// On Linux a file or folder name is a byte string. When it is not valid UTF-8 the runtime
/// lists it with U+FFFD in place of the bad bytes, and that path does not exist. Such a folder
/// is now listed again with the bytes of the names, which are kept in the form of
/// <see cref="Library.Common.IO.RawFileName"/>, so the entries are backed up instead of being
/// reported with the "UndecodableName" warning. The warning stays for a listing that still
/// gives a name that does not exist.
/// </summary>
public class UndecodableNameTests : BasicSetupHelper
{
    [DllImport("libc", SetLastError = true)]
    private static extern int mkdir(byte[] path, uint mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int creat(byte[] path, uint mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int unlink(byte[] path);

    [DllImport("libc", SetLastError = true)]
    private static extern int rmdir(byte[] path);

    /// <summary>The name "Mueller.txt" with a u-umlaut, in Latin-1 (0xFC)</summary>
    private static readonly byte[] FileName = Encoding.Latin1.GetBytes("M\u00fcller.txt");

    /// <summary>The name "Fotos Schoeneberg" with an o-umlaut, in Latin-1 (0xF6)</summary>
    private static readonly byte[] FolderName = Encoding.Latin1.GetBytes("Fotos Sch\u00f6neberg");

    /// <summary>
    /// Removes the entries with undecodable names, which the base class cannot delete.
    /// It runs before the tear down of the base class.
    /// </summary>
    [TearDown]
    public void RemoveUndecodableEntries()
    {
        if (!OperatingSystem.IsLinux())
            return;
        unlink(RawPath(this.DATAFOLDER, FileName));
        rmdir(RawPath(this.DATAFOLDER, FolderName));
    }

    /// <summary>Makes a null-terminated path from the folder and a raw name</summary>
    private static byte[] RawPath(string folder, byte[] name)
        => Encoding.UTF8.GetBytes(folder.TrimEnd('/') + "/").Concat(name).Append((byte)0).ToArray();

    /// <summary>Creates the file and folder with Latin-1 names, and a normal file</summary>
    private void CreateUndecodableEntries()
    {
        var fd = creat(RawPath(this.DATAFOLDER, FileName), Convert.ToUInt32("644", 8));
        Assert.That(fd, Is.GreaterThanOrEqualTo(0), "creat failed: " + Marshal.GetLastPInvokeError());
        close(fd);
        Assert.That(mkdir(RawPath(this.DATAFOLDER, FolderName), Convert.ToUInt32("755", 8)), Is.EqualTo(0), "mkdir failed: " + Marshal.GetLastPInvokeError());
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "plain.txt"), "plain");
    }

    [Test]
    [Category("Targeted")]
    public async Task EntriesWithUndecodableNamesAreBackedUp()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("Only Linux allows names that are not valid UTF-8");

        CreateUndecodableEntries();

        IBackupResults results;
        using (var c = new Controller("file://" + this.TARGETFOLDER, new Dictionary<string, string?>(this.TestOptions), null))
            results = await c.BackupAsync([this.DATAFOLDER]);

        Assert.That(results.Warnings, Is.Empty, "Warnings: " + string.Join(Environment.NewLine, results.Warnings));
        Assert.That(results.AddedFiles, Is.EqualTo(2), "The file with the Latin-1 name should be backed up with the plain file");
        Assert.That(results.AddedFolders, Is.EqualTo(2), "The folder with the Latin-1 name should be backed up with the source folder");
    }

    [Test]
    [Category("Targeted")]
    public async Task EntriesWithUndecodableNamesThatAreExcludedDoNotWarn()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("Only Linux allows names that are not valid UTF-8");

        CreateUndecodableEntries();

        // The patterns match the names in the form of RawFileName as well
        var exclude = new Library.Utility.FilterExpression(["*ller.txt", "*/Fotos Sch*/"], false);

        IBackupResults results;
        using (var c = new Controller("file://" + this.TARGETFOLDER, new Dictionary<string, string?>(this.TestOptions), null))
            results = await c.BackupAsync([this.DATAFOLDER], exclude);

        Assert.That(results.Warnings.Where(w => w.Contains("UndecodableName")), Is.Empty, "Warnings: " + string.Join(Environment.NewLine, results.Warnings));
        Assert.That(results.AddedFiles, Is.EqualTo(1), "The plain file should still be backed up");
    }
}
