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
/// A backup that is interrupted between the upload of a dblock file and its dindex file leaves a dblock
/// file that nothing refers to. A recreated database only knows its name and size.
/// </summary>
public class IndexForUnknownVolumeTests : BasicSetupHelper
{
    private Dictionary<string, string?> Options => TestOptions.Expand(new
    {
        no_encryption = true,
        blocksize = "10KB",
        dblock_size = "100KB",
        no_auto_compact = true
    });

    private async Task RunAsync(Func<Controller, Task<Library.Interface.IBasicResults>> operation, object? extra = null)
    {
        using var c = new Controller("file://" + TARGETFOLDER, Options.Expand(extra ?? new { }), null);
        TestUtils.AssertResults(await operation(c));
    }

    private Task BackupAsync(int seed)
    {
        var data = new byte[50 * 1024];
        new Random(seed).NextBytes(data);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, $"file{seed}.bin"), data);
        return RunAsync(async c => await c.BackupAsync([DATAFOLDER]));
    }

    [Test]
    [Category("Targeted")]
    public async Task AVolumeWithoutAnIndexDoesNotBreakTheVerificationAsync()
    {
        await BackupAsync(1);
        var before = Directory.GetFiles(TARGETFOLDER);
        await BackupAsync(2);

        // What is left of the second backup when it is interrupted before the first dindex file
        foreach (var file in Directory.GetFiles(TARGETFOLDER).Except(before).Where(x => !x.Contains(".dblock.")))
            File.Delete(file);
        Assert.That(Directory.GetFiles(TARGETFOLDER, "*.dblock.*"), Has.Length.GreaterThan(before.Count(x => x.Contains(".dblock."))));

        File.Delete(DBFILE);
        await RunAsync(async c => await c.RepairAsync());
        await BackupAsync(3);

        // The blocks in the dblock file are reported as extra, as nothing refers to them
        using (var c = new Controller("file://" + TARGETFOLDER, Options.Expand(new { full_remote_verification = true }), null))
        {
            var results = await c.TestAsync(long.MaxValue);
            Assert.That(results.Errors, Is.Empty);
            Assert.That(results.Verifications.Where(x => x.Key.Contains(".dindex.")).SelectMany(x => x.Value), Is.Empty);
        }

        // The volume is not used, so a compact removes it
        await RunAsync(async c => await c.CompactAsync(), new { threshold = 1 });
        Assert.That(Directory.GetFiles(TARGETFOLDER, "*.dblock.*"), Has.Length.EqualTo(Directory.GetFiles(TARGETFOLDER, "*.dindex.*").Length));

        File.Delete(DBFILE);
        await RunAsync(async c => await c.RepairAsync());
        await RunAsync(async c => await c.RestoreAsync(["*"]), new { restore_path = RESTOREFOLDER });
        TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, true, "restore");
    }
}
