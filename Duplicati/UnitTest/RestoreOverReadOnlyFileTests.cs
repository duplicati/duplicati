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
using System.Threading.Tasks;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// With --overwrite, a file that is read-only is put back like any other, and gets the attribute that
/// was backed up
/// </summary>
public class RestoreOverReadOnlyFileTests : BasicSetupHelper
{
    private string TargetFile => Path.Combine(DATAFOLDER, "file.bin");

    [TearDown]
    public void ClearReadOnly()
    {
        if (File.Exists(TargetFile))
            File.SetAttributes(TargetFile, FileAttributes.Normal);
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task AReadOnlyFileIsRestoredWithOverwriteAsync(
        [Values(0, 25 * 1024)] int length,
        [Values] bool changed,
        [Values] bool localBlocks)
    {
        var backedUp = new byte[length];
        new Random(1).NextBytes(backedUp);
        File.WriteAllBytes(TargetFile, backedUp);
        File.SetAttributes(TargetFile, FileAttributes.ReadOnly);

        var options = TestOptions.Expand(new { blocksize = "10KB", overwrite = true, restore_with_local_blocks = localBlocks });
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        if (changed)
        {
            // Only the first block differs when there are several
            var atRestore = length == 0 ? "written after the backup"u8.ToArray() : (byte[])backedUp.Clone();
            atRestore[0] ^= 0xff;
            File.SetAttributes(TargetFile, FileAttributes.Normal);
            File.WriteAllBytes(TargetFile, atRestore);
            File.SetAttributes(TargetFile, FileAttributes.ReadOnly);
        }

        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.RestoreAsync(null));

        Assert.That(Directory.GetFiles(DATAFOLDER), Is.EqualTo(new[] { TargetFile }));
        Assert.That(File.ReadAllBytes(TargetFile), Is.EqualTo(backedUp));
        Assert.That(File.GetAttributes(TargetFile).HasFlag(FileAttributes.ReadOnly), Is.True, "The attribute was not restored");
    }
}
