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
using Duplicati.CommandLine;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the progress output of the command line, which runs on a thread of its own
/// </summary>
[NonParallelizable]
public class CommandLinePeriodicOutputTests
{
    /// <summary>
    /// Creates the progress output of the backup and restore commands, which is private
    /// </summary>
    private static IDisposable CreatePeriodicOutput()
    {
        var type = typeof(ConsoleOutput).Assembly.GetType("Duplicati.CommandLine.Commands+PeriodicOutput", throwOnError: true)!;
        var sink = new ConsoleOutput(TextWriter.Null, new Dictionary<string, string>());
        return (IDisposable)Activator.CreateInstance(type, sink, TimeSpan.FromSeconds(5))!;
    }

    /// <summary>
    /// The output is disposed while the command leaves with an error. When the thread pool has
    /// not started its thread yet, the task is cancelled before it runs, and disposing it threw
    /// a TaskCanceledException that replaced the error of the command (seen on macOS in CI).
    /// </summary>
    [Test]
    public void DisposingBeforeTheThreadStartsDoesNotThrow()
    {
        // Keep every thread of the pool busy, so the thread of the output cannot start: add
        // blocking work until a piece of it is not started, which means no thread is free
        // The events are not disposed: the work that was not started runs after this test has
        // left, and waiting on a disposed event throws on the pool thread, which ends the process
        var release = new ManualResetEventSlim(false);
        try
        {
            var saturated = false;
            for (var i = 0; i < 1024 && !saturated; i++)
            {
                var started = new ManualResetEventSlim(false);
                ThreadPool.UnsafeQueueUserWorkItem(_ => { started.Set(); release.Wait(); }, null);
                saturated = !started.Wait(TimeSpan.FromMilliseconds(100));
            }
            Assert.That(saturated, Is.True, "The thread pool kept starting new threads");

            var output = CreatePeriodicOutput();
            Assert.DoesNotThrow(() => output.Dispose());
        }
        finally
        {
            release.Set();
        }
    }

    [Test]
    public void DisposingAfterTheThreadStartedDoesNotThrow()
    {
        var output = CreatePeriodicOutput();
        Thread.Sleep(100);
        Assert.DoesNotThrow(() => output.Dispose());
    }
}
