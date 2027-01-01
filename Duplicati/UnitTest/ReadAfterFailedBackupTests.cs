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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A failed upload leaves a volume that is not on the destination, with its blocks registered. The next
/// backup removes both, so the data is uploaded again. An operation that only reads must leave that to it.
/// </summary>
public class ReadAfterFailedBackupTests : BasicSetupHelper
{
    private Dictionary<string, string?> Options => TestOptions.Expand(new
    {
        blocksize = "10KB",
        dblock_size = "100KB",
        number_of_retries = 0
    });

    private static string ErrorTarget(string folder)
        => new DeterministicErrorBackend().ProtocolKey + "://" + folder;

    [TearDown]
    public void ResetErrors()
        => DeterministicErrorBackend.ErrorGenerator = null;

    [TestCase("test")]
    [TestCase("restore")]
    [Category("Targeted")]
    public async Task ABackupAfterAReadUploadsTheMissingDataAsync(string operation)
    {
        void WriteFile(string name, int seed)
        {
            var data = new byte[50 * 1024];
            new Random(seed).NextBytes(data);
            File.WriteAllBytes(Path.Combine(DATAFOLDER, name), data);
        }

        BackendLoader.AddBackend(new DeterministicErrorBackend());
        var target = ErrorTarget(TARGETFOLDER);

        WriteFile("first.bin", 0);
        using (var c = new Controller(target, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // The connection is lost after the first volumes
        for (var i = 1; i <= 20; i++)
            WriteFile($"new{i}.bin", i);
        var uploads = 0;
        DeterministicErrorBackend.ErrorGenerator = (action, name) =>
            action == DeterministicErrorBackend.BackendAction.PutBefore && name.Contains("dblock") && Interlocked.Increment(ref uploads) > 2;
        using (var c = new Controller(target, Options, null))
            Assert.CatchAsync(async () => await c.BackupAsync([DATAFOLDER]));
        DeterministicErrorBackend.ErrorGenerator = null;

        using (var c = new Controller(target, Options.Expand(new { version = 0, restore_path = RESTOREFOLDER }), null))
            if (operation == "test")
                await c.TestAsync(1);
            else
                // The failed version is not complete, so its restore fails on a file that was not uploaded
                Assert.CatchAsync(async () => await c.RestoreAsync(["*"]));
        Directory.Delete(RESTOREFOLDER, true);
        Directory.CreateDirectory(RESTOREFOLDER);

        using (var c = new Controller(target, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        using (var c = new Controller(target, Options.Expand(new { restore_path = RESTOREFOLDER, restore_with_local_blocks = false }), null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));
        TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, false, "Restore");

        // Everything has to be on the destination, also when the local database is lost
        File.Delete(DBFILE);
        using (var c = new Controller(target, Options, null))
            TestUtils.AssertResults(await c.RepairAsync());
    }
}
