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
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Operations can run at the same time in one process (#2775), and each one with
/// --force-locale must keep its own locale while the other starts and ends.
/// </summary>
[Category("Targeted")]
public class LocaleChangeTests
{
    [Test]
    public async Task AnOperationKeepsItsLocaleWhenAnotherOneEndsAsync()
    {
        var firstStarted = new TaskCompletionSource();
        var firstEnded = new TaskCompletionSource();
        var secondStarted = new TaskCompletionSource();

        var first = RunOperation(async () =>
        {
            using (new LocaleChange(new CultureInfo("fr-FR")))
            {
                firstStarted.SetResult();
                await secondStarted.Task;
            }
            firstEnded.SetResult();
        });

        var second = RunOperation(async () =>
        {
            await firstStarted.Task;
            using (new LocaleChange(new CultureInfo("de-DE")))
            {
                secondStarted.SetResult();
                await firstEnded.Task;
                Assert.That(ReadLocaleOnNewThread(), Is.EqualTo(("de-DE", "de-DE")), "The other operation changed the locale of this one");
            }
        });

        await Task.WhenAll(first, second);
    }

    [Test]
    public async Task TheLocaleIsSetForTheOperationAndResetWhenItEndsAsync()
    {
        var before = ReadLocaleOnNewThread();
        await RunOperation(() =>
        {
            using (new LocaleChange(new CultureInfo("fr-FR")))
                Assert.That(ReadLocaleOnNewThread(), Is.EqualTo(("fr-FR", "fr-FR")));
            Assert.That(ReadLocaleOnNewThread(), Is.EqualTo(before));
            return Task.CompletedTask;
        });
        Assert.That(ReadLocaleOnNewThread(), Is.EqualTo(before));
    }

    /// <summary>
    /// Starts an operation without the context of the test, which sets a culture of its own,
    /// as an operation of the server starts without one
    /// </summary>
    private static Task RunOperation(Func<Task> operation)
    {
        using (ExecutionContext.SuppressFlow())
            return Task.Run(operation);
    }

    /// <summary>
    /// Reads the locale on a new thread, as the threads an operation starts see it
    /// </summary>
    private static (string, string) ReadLocaleOnNewThread()
    {
        (string, string) seen = default;
        var thread = new Thread(() => seen = (CultureInfo.CurrentCulture.Name, CultureInfo.CurrentUICulture.Name));
        thread.Start();
        thread.Join();
        return seen;
    }
}
