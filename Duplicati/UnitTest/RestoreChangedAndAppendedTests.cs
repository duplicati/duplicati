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
using System.Threading.Tasks;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Restores a file that was both changed and appended to after the backup, as a file with a
/// header that is updated when it grows. The partial last block of the backed-up file still
/// matches, but more follows it in the file on disk, which must not count as part of the block.
/// </summary>
public class RestoreChangedAndAppendedTests : BasicSetupHelper
{
    private const int BlockSize = 10 * 1024;

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>
    /// Gets the content with the first byte changed and more added at the end
    /// </summary>
    private static byte[] ChangeAndAppend(byte[] content, int appended)
    {
        byte[] changed = [.. content, .. Bytes(appended, 2)];
        changed[0] ^= 0xff;
        return changed;
    }

    private async Task RunAsync(Dictionary<string, string> extraOptions, Func<Controller, Task<Library.Interface.IBasicResults>> operation)
    {
        var options = new Dictionary<string, string?>(TestOptions);
        foreach (var kv in extraOptions)
            options[kv.Key] = kv.Value;

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        TestUtils.AssertResults(await operation(c));
    }

    private Task BackUpAsync()
        => RunAsync([], async c => await c.BackupAsync([DATAFOLDER]));

    [Test]
    [Category("RestoreHandler")]
    // The added data ends in the last block of the backed-up file, fills it, and goes past it
    [TestCase(25 * 1024, 1)]
    [TestCase(25 * 1024, 5 * 1024)]
    [TestCase(25 * 1024, 30 * 1024)]
    // The backed-up file ends with a whole block
    [TestCase(2 * BlockSize, 5 * 1024)]
    public async Task TheFileIsPutBackWithOverwriteAsync(int backedUpLength, int appended)
    {
        var file = Path.Combine(DATAFOLDER, "file.bin");
        var backedUp = Bytes(backedUpLength, 1);
        File.WriteAllBytes(file, backedUp);
        await BackUpAsync();

        File.WriteAllBytes(file, ChangeAndAppend(backedUp, appended));
        await RunAsync(new() { ["overwrite"] = "true" }, async c => await c.RestoreAsync(null));

        Assert.That(File.ReadAllBytes(file), Is.EqualTo(backedUp));
    }

    [Test]
    [Category("RestoreHandler")]
    [TestCase(false)]
    [TestCase(true)]
    public async Task TheBackedUpVersionIsPutBesideTheFileWithoutOverwriteAsync(bool useLocalBlocks)
    {
        var file = Path.Combine(DATAFOLDER, "file.bin");
        var backedUp = Bytes(25 * 1024, 1);
        File.WriteAllBytes(file, backedUp);
        await BackUpAsync();

        var changed = ChangeAndAppend(backedUp, 5 * 1024);
        File.WriteAllBytes(file, changed);
        await RunAsync(new() { ["overwrite"] = "false", ["restore-with-local-blocks"] = useLocalBlocks.ToString() }, async c => await c.RestoreAsync(null));

        Assert.That(File.ReadAllBytes(file), Is.EqualTo(changed), "the file that was there is left as it was");
        var beside = Directory.EnumerateFiles(DATAFOLDER).Where(x => x != file).ToArray();
        Assert.That(beside, Has.Length.EqualTo(1));
        Assert.That(File.ReadAllBytes(beside[0]), Is.EqualTo(backedUp));
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task TheFileIsPutBackWithTheBlocksOfTheOriginalFileAsync()
    {
        var backedUp = Bytes(25 * 1024, 1);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "file.bin"), backedUp);
        await BackUpAsync();

        // The original is unchanged, so its first block repairs the copy in the restore folder
        var restored = Path.Combine(RESTOREFOLDER, "file.bin");
        File.WriteAllBytes(restored, ChangeAndAppend(backedUp, 5 * 1024));
        await RunAsync(
            new() { ["overwrite"] = "true", ["restore-with-local-blocks"] = "true", ["restore-path"] = RESTOREFOLDER },
            async c => await c.RestoreAsync(null));

        Assert.That(File.ReadAllBytes(restored), Is.EqualTo(backedUp));
    }
}
