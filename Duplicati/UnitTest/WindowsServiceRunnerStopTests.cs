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
using System.Threading;
using Duplicati.Library.AutoUpdater;
using Duplicati.Service;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("Service")]
public class WindowsServiceRunnerStopTests
{
    [Test]
    public void InProcessRunner_StopWhileRunning_SignalsTokenAndExitsCleanly()
    {
        using var entered = new ManualResetEventSlim(false);
        int? stoppedFailureCode = -1;
        var cancelledObserved = false;

        using var runner = new Runner(
            PackageHelper.NamedExecutable.Server,
            [],
            inProcess: true,
            onStartedAction: null,
            onStoppedAction: code => stoppedFailureCode = code,
            logMessage: (_, _) => { },
            secretArgs: null,
            inProcessRunOverride: ct =>
            {
                entered.Set();
                ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
                cancelledObserved = ct.IsCancellationRequested;
                return 0;
            });

        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));

        // Repeated Stop() calls must be idempotent
        runner.Stop();
        runner.Stop();

        Assert.IsTrue(runner.Wait(TimeSpan.FromSeconds(5)), "Runner should stop cleanly within timeout.");
        Assert.IsTrue(cancelledObserved, "In-process host must observe cancellation token on Stop().");
        Assert.IsNull(stoppedFailureCode, "A requested stop must not report a failed exit code.");
    }

    [Test]
    public void InProcessRunner_StopDuringStartupBeforeHostRuns_CancelsImmediately()
    {
        using var gate = new ManualResetEventSlim(false);
        var hostInvoked = false;
        int? stoppedFailureCode = -1;

        using var runner = new Runner(
            PackageHelper.NamedExecutable.Agent,
            [],
            inProcess: true,
            onStartedAction: () => gate.Wait(TimeSpan.FromSeconds(5)),
            onStoppedAction: code => stoppedFailureCode = code,
            logMessage: (_, _) => { },
            secretArgs: null,
            inProcessRunOverride: _ =>
            {
                hostInvoked = true;
                return 0;
            });

        // Stop requested before startup callback completes
        runner.Stop();
        gate.Set();

        Assert.IsTrue(runner.Wait(TimeSpan.FromSeconds(5)));
        Assert.IsFalse(hostInvoked, "Host should not start after Stop() was already invoked during startup.");
        Assert.IsNull(stoppedFailureCode);
    }

    [Test]
    public void InProcessRunner_WaitTimeout_ReturnsFalseWhenHostHangs()
    {
        using var releaseHost = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);

        using var runner = new Runner(
            PackageHelper.NamedExecutable.Server,
            [],
            inProcess: true,
            onStartedAction: null,
            onStoppedAction: _ => { },
            logMessage: (_, _) => { },
            secretArgs: null,
            inProcessRunOverride: _ =>
            {
                entered.Set();
                releaseHost.Wait(TimeSpan.FromSeconds(5));
                return 0;
            });

        Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
        runner.Stop();

        Assert.IsFalse(runner.Wait(TimeSpan.FromMilliseconds(100)), "Wait must return false when host exceeds timeout.");

        releaseHost.Set();
        Assert.IsTrue(runner.Wait(TimeSpan.FromSeconds(5)));
    }

    [Test]
    public void InProcessRunner_UnexpectedErrorExit_ReportsFailureCodeAndDoesNotSelfDeadlockOnStopInCallback()
    {
        int? reportedFailureCode = null;
        var waitReturnedOnRunnerThread = false;
        using var runnerAssigned = new ManualResetEventSlim(false);
        using var callbackCompleted = new ManualResetEventSlim(false);
        Runner? runnerRef = null;

        runnerRef = new Runner(
            PackageHelper.NamedExecutable.Server,
            [],
            inProcess: true,
            onStartedAction: null,
            onStoppedAction: code =>
            {
                reportedFailureCode = code;
                // Simulate ServiceControl calling base.Stop() -> DoStop() -> runner.Stop() + runner.Wait() on the runner thread
                runnerRef!.Stop();
                waitReturnedOnRunnerThread = runnerRef.Wait(TimeSpan.FromSeconds(2));
                callbackCompleted.Set();
            },
            logMessage: (_, _) => { },
            secretArgs: null,
            inProcessRunOverride: _ =>
            {
                runnerAssigned.Wait(TimeSpan.FromSeconds(5));
                return 42;
            });

        using (runnerRef)
        {
            runnerAssigned.Set();
            Assert.IsTrue(callbackCompleted.Wait(TimeSpan.FromSeconds(5)));
            Assert.IsTrue(waitReturnedOnRunnerThread, "Wait on the runner thread itself must not self-deadlock.");
            Assert.IsTrue(runnerRef.Wait(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(42, reportedFailureCode);
        }
    }
}
