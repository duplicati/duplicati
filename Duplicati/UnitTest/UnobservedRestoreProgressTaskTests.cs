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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[NonParallelizable]
public class UnobservedRestoreProgressTaskTests : BasicSetupHelper
{
    /// <summary>
    /// Backs up one file, damages the only block volume and restores the file, which fails.
    /// This is a method of its own, so nothing keeps the tasks of the restore alive when it has returned.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task RunFailingRestoreAsync()
    {
        var options = TestOptions.Expand(new { no_encryption = "true" });

        var data = new byte[256 * 1024];
        new Random(42).NextBytes(data);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "file.bin"), data);

        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // Overwrite the middle of the block volume, so its hash no longer matches
        var dblock = Directory.GetFiles(TARGETFOLDER, "*.dblock.*").Single();
        using (var fs = new FileStream(dblock, FileMode.Open, FileAccess.Write))
        {
            fs.Seek(fs.Length / 2, SeekOrigin.Begin);
            fs.Write(new byte[64]);
        }

        options["restore-path"] = RESTOREFOLDER;
        try
        {
            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            var results = await c.RestoreAsync(["*"]);
            Assert.That(results.Errors, Is.Not.Empty, "The restore should report the damaged volume.");
        }
        catch (Exception ex) when (ex is not AssertionException)
        {
            // A failed restore may also throw, which is fine here
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task FailedRestoreDoesNotLeaveProgressUpdaterUnobservedAsync()
    {
        var unobserved = new ConcurrentQueue<Exception>();
        void Record(object? sender, UnobservedTaskExceptionEventArgs e) => unobserved.Enqueue(e.Exception);

        TaskScheduler.UnobservedTaskException += Record;
        try
        {
            await RunFailingRestoreAsync();

            // The progress updater wakes up once a second, so wait for more than that
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(100);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Record;
        }

        // Other tests may have left tasks behind, so only the restore handler is looked at
        Assert.That(unobserved.Select(x => x.ToString()).Where(x => x.Contains("RestoreHandler")), Is.Empty);
    }
}
