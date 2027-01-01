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
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A stop or an abort can arrive while a failed transfer waits for its next attempt, or as the last
/// attempt fails. The operation has to end, and an upload that failed has to be reported.
/// </summary>
public class StopWhileRetryingTests : BasicSetupHelper
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private Dictionary<string, string?> Options => TestOptions.Expand(new
    {
        blocksize = "10KB",
        dblock_size = "100KB",
        no_auto_compact = true
    });

    private string ErrorTarget => new DeterministicErrorBackend().ProtocolKey + "://" + TARGETFOLDER;

    [SetUp]
    public void WriteSourceFiles()
    {
        BackendLoader.AddBackend(new DeterministicErrorBackend());
        for (var i = 0; i < 10; i++)
        {
            var data = new byte[50 * 1024];
            new Random(i).NextBytes(data);
            File.WriteAllBytes(Path.Combine(DATAFOLDER, $"file{i}.bin"), data);
        }
    }

    [TearDown]
    public void ResetErrors()
        => DeterministicErrorBackend.ErrorGenerator = null;

    /// <summary>
    /// Fails the transfers that match, and gives a signal at the first of them
    /// </summary>
    private static Task FailTransfers(Func<DeterministicErrorBackend.BackendAction, string, bool> match)
    {
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DeterministicErrorBackend.ErrorGenerator = (action, name) =>
        {
            if (!match(action, name))
                return false;
            failed.TrySetResult();
            return true;
        };
        return failed.Task;
    }

    [TestCase(false)]
    [TestCase(true)]
    [Category("Targeted")]
    public async Task ARestoreEndsWhenStoppedBetweenAttemptsAsync(bool abort)
    {
        using (var c = new Controller(ErrorTarget, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        var failed = FailTransfers((action, name) => action == DeterministicErrorBackend.BackendAction.GetBefore && name.Contains(".dblock."));

        // The wait between the attempts is far longer than the time the test gives the restore to end
        using var controller = new Controller(ErrorTarget, Options.Expand(new { number_of_retries = 5, retry_delay = "1h", restore_path = RESTOREFOLDER, restore_with_local_blocks = false }), null);
        var restore = Task.Run(() => controller.RestoreAsync(["*"]));
        await failed.WaitAsync(Timeout);
        await Task.Delay(1000);

        if (abort)
            await controller.AbortAsync();
        else
            await controller.StopAsync();

        Assert.That(await Task.WhenAny(restore, Task.Delay(Timeout)), Is.SameAs(restore), "The restore did not end");
        // The outcome is not what is tested here, but an abort is reported by an exception
        try { await restore; }
        catch (Exception ex) { TestContext.Progress.WriteLine($"The restore ended with: {ex.Message}"); }
    }

    [Test]
    [Category("Targeted")]
    public void AFailedUploadIsReportedWhenStoppedAtTheLastAttempt()
    {
        Controller? controller = null;
        var stopped = 0;
        DeterministicErrorBackend.ErrorGenerator = (action, name) =>
        {
            if (action != DeterministicErrorBackend.BackendAction.PutBefore || !name.Contains(".dblock."))
                return false;
            if (Interlocked.Exchange(ref stopped, 1) == 0)
                controller!.StopAsync().Wait();
            return true;
        };

        using (controller = new Controller(ErrorTarget, Options.Expand(new { number_of_retries = 0 }), null))
            Assert.That(
                Assert.CatchAsync(() => controller.BackupAsync([DATAFOLDER]).WaitAsync(Timeout), "The failed upload was not reported"),
                Is.Not.InstanceOf<TimeoutException>(), "The backup did not end");
    }

    [Test]
    [Category("Targeted")]
    public async Task AFailedUploadIsReportedWhenStoppedBetweenAttemptsAsync()
    {
        var failed = FailTransfers((action, name) => action == DeterministicErrorBackend.BackendAction.PutBefore && name.Contains(".dblock."));

        using var controller = new Controller(ErrorTarget, Options.Expand(new { number_of_retries = 5, retry_delay = "1h" }), null);
        var backup = Task.Run(() => controller.BackupAsync([DATAFOLDER]));
        await failed.WaitAsync(Timeout);
        await Task.Delay(1000);
        await controller.StopAsync();

        Assert.That(await Task.WhenAny(backup, Task.Delay(Timeout)), Is.SameAs(backup), "The backup did not end");
        Assert.CatchAsync(async () => await backup, "The failed upload was not reported");
    }
}
