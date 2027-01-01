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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Operation.Restore;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that blocks with only zeros are left as holes when a file is restored with --restore-sparse-files
/// </summary>
public class RestoreSparseFilesTests : BasicSetupHelper
{
    /// <summary>
    /// The block size. NTFS allocates sparse files in units of 64 KiB, so a block is larger
    /// than that for a hole to show in the space the file takes.
    /// </summary>
    private const int BlockSize = 256 * 1024;

    /// <summary>
    /// The name of the file with holes
    /// </summary>
    private const string FileName = "disk.img";

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

    /// <summary>
    /// Gets the space a file takes on disk, on Windows
    /// </summary>
    private static long AllocatedSize(string path)
    {
        var low = GetCompressedFileSizeW(path, out var high);
        return ((long)high << 32) | low;
    }

    /// <summary>
    /// Builds a file of data, zeros, data and zeros at the end, so there is a hole inside the
    /// file and one that ends it
    /// </summary>
    private static byte[] BuildContent()
    {
        var content = new byte[BlockSize * 26];
        var rng = new Random(42);
        rng.NextBytes(content.AsSpan(0, BlockSize));
        rng.NextBytes(content.AsSpan(BlockSize * 17, BlockSize));
        return content;
    }

    private Dictionary<string, string?> BackupOptions()
        => new Dictionary<string, string?>(TestOptions) { ["blocksize"] = $"{BlockSize}b" };

    private Dictionary<string, string?> RestoreOptions(bool sparse)
        => new Dictionary<string, string?>(BackupOptions())
        {
            ["restore-path"] = RESTOREFOLDER,
            ["restore-with-local-blocks"] = "false",
            ["restore-sparse-files"] = sparse ? "true" : "false",
        };

    private async Task<byte[]> BackupAsync()
    {
        var content = BuildContent();
        File.WriteAllBytes(Path.Combine(DATAFOLDER, FileName), content);
        using var c = new Controller("file://" + TARGETFOLDER, BackupOptions(), null);
        TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        return content;
    }

    private async Task RestoreAsync(Dictionary<string, string?> options, params string[] expectedWarnings)
    {
        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.RestoreAsync(["*"]);
        TestUtils.AssertResults(results, expectedWarnings);
        foreach (var warning in expectedWarnings)
            Assert.That(results.Warnings, Has.Some.Contains(warning));
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task TheZerosOfARestoredFileAreLeftAsHoles()
    {
        var content = await BackupAsync();
        await RestoreAsync(RestoreOptions(sparse: true));

        var restored = Path.Combine(RESTOREFOLDER, FileName);
        Assert.That(File.ReadAllBytes(restored), Is.EqualTo(content), "The restored file differs from the source");

        if (OperatingSystem.IsWindows())
        {
            Assert.That(File.GetAttributes(restored).HasFlag(FileAttributes.SparseFile), Is.True, "The file is not marked sparse");
            // Two blocks hold data, and the other 24 are zeros
            Assert.That(AllocatedSize(restored), Is.LessThanOrEqualTo(BlockSize * 4L), "The zeros take space on disk");
        }
    }

    [Test]
    [Category("RestoreHandler")]
    [Platform("Win")]
    public async Task WithoutTheOptionTheZerosAreWritten()
    {
        var content = await BackupAsync();
        await RestoreAsync(RestoreOptions(sparse: false));

        var restored = Path.Combine(RESTOREFOLDER, FileName);
        Assert.That(File.ReadAllBytes(restored), Is.EqualTo(content));
        Assert.That(File.GetAttributes(restored).HasFlag(FileAttributes.SparseFile), Is.False);
        Assert.That(AllocatedSize(restored), Is.EqualTo((long)content.Length));
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task ZerosOverOlderDataInTheTargetAreWritten()
    {
        var content = await BackupAsync();

        // A file in the way with data where the backup has zeros, so the file is updated in place
        var restored = Path.Combine(RESTOREFOLDER, FileName);
        var old = new byte[content.Length];
        Array.Fill(old, (byte)0xAA);
        File.WriteAllBytes(restored, old);

        var options = RestoreOptions(sparse: true);
        options["overwrite"] = "true";
        await RestoreAsync(options);

        Assert.That(File.ReadAllBytes(restored), Is.EqualTo(content), "Older data was left where the backup has zeros");
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task WithPreallocationTheFileIsWrittenInFull()
    {
        var content = await BackupAsync();
        var options = RestoreOptions(sparse: true);
        options["restore-preallocate-size"] = "true";
        // Preallocation writes the whole file, so the restore says that the sparse option has no effect
        await RestoreAsync(options, "OptionOverriddenByAnother");

        var restored = Path.Combine(RESTOREFOLDER, FileName);
        Assert.That(File.ReadAllBytes(restored), Is.EqualTo(content));
        if (OperatingSystem.IsWindows())
            Assert.That(File.GetAttributes(restored).HasFlag(FileAttributes.SparseFile), Is.False);
    }

    [Test]
    public void ABlockIsAllZerosOnlyWithoutAnyOtherByte()
    {
        Assert.That(SparseBlockWriter.IsAllZero([]), Is.True);
        Assert.That(SparseBlockWriter.IsAllZero(new byte[4096]), Is.True);
        var data = new byte[4096];
        data[^1] = 1;
        Assert.That(SparseBlockWriter.IsAllZero(data), Is.False);
    }

    [Test]
    public async Task AStreamThatIsNotAFileGetsEveryBlock()
    {
        using var ms = new MemoryStream();
        var writer = new SparseBlockWriter(ms, "memory", enabled: true);
        await writer.WriteAsync(new byte[16], CancellationToken.None);
        await writer.WriteAsync(new byte[] { 1, 2 }, CancellationToken.None);
        writer.Complete(18);

        Assert.That(ms.ToArray(), Is.EqualTo(new byte[16].Concat(new byte[] { 1, 2 }).ToArray()));
    }

    [Test]
    public async Task ZerosAtTheEndStillGiveTheFullLength()
    {
        var path = Path.Combine(DATAFOLDER, "tail");
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.ReadWrite))
        {
            var writer = new SparseBlockWriter(fs, path, enabled: true);
            await writer.WriteAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);
            await writer.WriteAsync(new byte[BlockSize], CancellationToken.None);
            Assert.That(fs.Length, Is.EqualTo(3), "The zeros at the end were written");
            writer.Complete(3 + BlockSize);
        }

        var expected = new byte[3 + BlockSize];
        expected[0] = 1; expected[1] = 2; expected[2] = 3;
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(expected));
    }
}
