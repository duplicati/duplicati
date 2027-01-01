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
using System.IO.Compression;
using System.Linq;
using Duplicati.Library.Utility;
using Duplicati.Server;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The file that a restore to the browser is packed into holds restored data in the temporary
/// folder, which other users can list, so only the user that runs the server can read it
/// </summary>
public class RestoreDownloadPackTests
{
    private static string WriteRestoredFile(string folder, string name, string content)
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, content);
        // As a restore leaves it with the common umask
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        return path;
    }

    [Test]
    [Category("Targeted")]
    public void ASingleFileIsLimitedToTheOwner()
    {
        using var folder = new TempFolder();
        WriteRestoredFile(folder!, "one.txt", "restored");

        var packed = RestoreDownload.Pack(folder!);
        Assert.That(packed, Is.Not.Null);
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(packed!.Value.Name, Is.EqualTo("one.txt"));
                Assert.That(File.ReadAllText(packed.Value.Path), Is.EqualTo("restored"));
                Assert.That(FilePermissionHelper.IsLimitedToOwner(packed.Value.Path), Is.True, FilePermissionHelper.DescribeAccess(packed.Value.Path));
            });
        }
        finally
        {
            File.Delete(packed!.Value.Path);
        }
    }

    [Test]
    [Category("Targeted")]
    public void SeveralFilesArePackedIntoAZipFileLimitedToTheOwner()
    {
        using var folder = new TempFolder();
        WriteRestoredFile(folder!, "one.txt", "first");
        Directory.CreateDirectory(Path.Combine(folder!, "sub"));
        WriteRestoredFile(Path.Combine(folder!, "sub"), "two.txt", "second");

        var packed = RestoreDownload.Pack(folder!);
        Assert.That(packed, Is.Not.Null);
        try
        {
            Assert.That(packed!.Value.Name, Is.EqualTo(RestoreDownload.ZipName));
            Assert.That(FilePermissionHelper.IsLimitedToOwner(packed.Value.Path), Is.True, FilePermissionHelper.DescribeAccess(packed.Value.Path));

            using (var zip = ZipFile.OpenRead(packed.Value.Path))
                Assert.That(zip.Entries.Select(x => x.FullName.Replace('\\', '/')).OrderBy(x => x), Is.EqualTo(new[] { "one.txt", "sub/two.txt" }));
        }
        finally
        {
            File.Delete(packed!.Value.Path);
        }
    }
}
