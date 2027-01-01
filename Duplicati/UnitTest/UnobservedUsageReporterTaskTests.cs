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
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using CoCoL;
using Duplicati.Library.UsageReporter;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Usage reporting is best effort. Stopping its queue must not leave write tasks faulted
/// and unobserved, or the CLI and server report an unrelated error when the GC runs.
/// </summary>
[TestFixture]
[NonParallelizable]
public class UnobservedUsageReporterTaskTests
{
    /// <summary>
    /// Supplies an isolated channel without starting the real reporter or uploader.
    /// Restore the reporter's static state even if the assertion or channel fails.
    /// </summary>
    private static async Task WithReportChannelAsync(IChannel<ReportItem> channel, Func<Task> action)
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        var channelField = typeof(Reporter).GetField("_eventChannel", flags)!;
        var levelField = typeof(Reporter).GetField("Cached_MaxReportLevel", flags)!;
        var previousChannel = channelField.GetValue(null);
        var previousLevel = levelField.GetValue(null);
        try
        {
            channelField.SetValue(null, channel);
            levelField.SetValue(null, ReportType.Information);
            await action();
        }
        finally
        {
            channelField.SetValue(null, previousChannel);
            levelField.SetValue(null, previousLevel);
            await channel.RetireAsync(true);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ReportWhileStoppingAsync(string name, bool retireBeforeWriting)
    {
        var channel = ChannelManager.CreateChannel<ReportItem>(name: name);
        await WithReportChannelAsync(channel, async () =>
        {
            if (retireBeforeWriting)
                await channel.RetireAsync(true);

            // No reader: these writes are either pending when the queue retires,
            // or are attempted after it is already retired.
            Reporter.Report("event", "data");
            Reporter.Report("count", 42L);
            Reporter.Report(new InvalidOperationException("test exception"));

            if (!retireBeforeWriting)
                await channel.RetireAsync(true);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    [Category("Targeted")]
    public async Task ReportingToARetiredChannelDoesNotLeaveUnobservedTasksAsync(bool retireBeforeWriting)
    {
        var channelName = "UsageReporterRetirement-" + Guid.NewGuid().ToString("N");
        var unobserved = new ConcurrentQueue<Exception>();
        void Record(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            foreach (var exception in e.Exception.Flatten().InnerExceptions.OfType<RetiredException>())
                if (exception.Message.Contains(channelName, StringComparison.Ordinal))
                {
                    unobserved.Enqueue(exception);
                    e.SetObserved();
                }
        }

        TaskScheduler.UnobservedTaskException += Record;
        try
        {
            await ReportWhileStoppingAsync(channelName, retireBeforeWriting);

            // The tasks are fire-and-forget, so let the write continuations and finalizers run.
            // Only exceptions from this test's channel are counted.
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(50);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Record;
        }

        Assert.That(unobserved, Is.Empty);
    }

    [Test]
    [Category("Targeted")]
    public async Task ReportingStillDeliversEventsWithoutWaitingForAReaderAsync()
    {
        var channel = ChannelManager.CreateChannel<ReportItem>();
        await WithReportChannelAsync(channel, async () =>
        {
            // The report calls must return before a reader exists.
            await Task.Run(() =>
            {
                Reporter.Report("event", "data");
                Reporter.Report("count", 42L);
                Reporter.Report(new InvalidOperationException("test exception"));
            }).WaitAsync(TimeSpan.FromSeconds(5));
            var reports = await Task.WhenAll(Enumerable.Range(0, 3)
                .Select(_ => channel.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5))));

            Assert.That(reports.Single(x => x.EventName == "event").Data, Is.EqualTo("data"));
            Assert.That(reports.Single(x => x.EventName == "count").Count, Is.EqualTo(42L));
            Assert.That(reports.Single(x => x.EventName == "EXCEPTION").Data, Does.Contain(nameof(InvalidOperationException)));
        });
    }
}
