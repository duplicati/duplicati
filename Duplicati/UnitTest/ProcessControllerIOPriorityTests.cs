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
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.Versioning;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The background IO priority is a setting of the whole process, and operations can run at the
/// same time in one process (#2775). The first operation that ends must not restore the priority
/// while another one still runs with --use-background-io-priority.
/// </summary>
[Category("Targeted")]
[Platform("Win")]
[SupportedOSPlatform("windows")]
public class ProcessControllerIOPriorityTests
{
    [Test]
    public void TheBackgroundPriorityStaysUntilTheLastOperationEnds()
    {
        var original = ReadIOPriority();
        Assume.That(original, Is.Not.EqualTo(Win32.IO_PRIORITY_HINT.IoPriorityVeryLow), "The test process already runs in the background");

        var first = new ProcessController(CreateOptions());
        var second = new ProcessController(CreateOptions());
        try
        {
            Assert.That(ReadIOPriority(), Is.EqualTo(Win32.IO_PRIORITY_HINT.IoPriorityVeryLow));

            first.Dispose();
            Assert.That(ReadIOPriority(), Is.EqualTo(Win32.IO_PRIORITY_HINT.IoPriorityVeryLow), "The first operation to end restored the priority of the one still running");
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }

        Assert.That(ReadIOPriority(), Is.EqualTo(original), "The priority was not restored when the last operation ended");
    }

    private static Options CreateOptions()
        => new Options(new Dictionary<string, string?>
        {
            ["use-background-io-priority"] = "true",
            ["allow-sleep"] = "true"
        });

    private static Win32.IO_PRIORITY_HINT ReadIOPriority()
    {
        var mode = Win32.IO_PRIORITY_HINT.IoPriorityNormal;
        var res = Win32.NtQueryInformationProcess(Process.GetCurrentProcess().Handle, Win32.PROCESS_INFORMATION_CLASS.ProcessIoPriority, ref mode, sizeof(int), System.IntPtr.Zero);
        Assert.That(res, Is.EqualTo(0), "Could not read the IO priority");
        return mode;
    }
}
