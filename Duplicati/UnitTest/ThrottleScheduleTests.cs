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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Speed limits for times of the day (#2921)
/// </summary>
public class ThrottleScheduleTests : BasicSetupHelper
{
    // 2026-11-30 is a Monday
    private static DateTime At(int day, int hour, int minute) => new DateTime(2026, 11, 30, hour, minute, 0, DateTimeKind.Local).AddDays(day);

    [Test]
    [Category("Targeted")]
    [TestCase("08:00-18:00=1MB", 0, 7, 59, 0L)]
    [TestCase("08:00-18:00=1MB", 0, 8, 0, 1024L * 1024)]
    [TestCase("08:00-18:00=1MB", 0, 17, 59, 1024L * 1024)]
    [TestCase("08:00-18:00=1MB", 0, 18, 0, 0L)]
    [TestCase("Mon-Fri 08:00-18:00=1MB", 5, 12, 0, 0L)] // Saturday
    [TestCase("Mon-Fri 08:00-18:00=1MB", 4, 12, 0, 1024L * 1024)] // Friday
    [TestCase("Sat,Sun 10:00-12:00=500KB", 6, 11, 0, 500L * 1024)] // Sunday
    [TestCase("Fri-Mon 10:00-12:00=500KB", 1, 11, 0, 0L)] // Tuesday is not in Fri-Mon
    [TestCase("Fri-Mon 10:00-12:00=500KB", 0, 11, 0, 500L * 1024)] // Monday is
    [TestCase("22:00-06:00=2MB", 0, 23, 0, 2048L * 1024)]
    [TestCase("22:00-06:00=2MB", 1, 5, 59, 2048L * 1024)]
    [TestCase("22:00-06:00=2MB", 1, 6, 0, 0L)]
    [TestCase("Fri 22:00-06:00=2MB", 5, 3, 0, 2048L * 1024)] // Saturday night, started on Friday
    [TestCase("Fri 22:00-06:00=2MB", 4, 3, 0, 0L)] // Friday night, started on Thursday
    [TestCase("08:00-18:00=1MB; 12:00-13:00=100KB", 0, 12, 30, 100L * 1024)] // the lowest applies
    [TestCase("08:00-18:00=200", 0, 12, 0, 200L * 1024)] // kilobytes without a unit
    public void AWindowHoldsTheTimesItSays(string schedule, int day, int hour, int minute, long expected)
        => Assert.That(ThrottleSchedule.Parse(schedule, "throttle-upload-schedule")!.LimitAt(At(day, hour, minute)), Is.EqualTo(expected));

    [Test]
    [Category("Targeted")]
    [TestCase("08:00-18:00")]
    [TestCase("8-18=1MB")]
    [TestCase("08:00-25:00=1MB")]
    [TestCase("08:00-08:00=1MB")]
    [TestCase("Someday 08:00-18:00=1MB")]
    [TestCase("08:00-18:00=fast")]
    public void AWindowThatCannotBeReadIsReported(string schedule)
        => Assert.That(() => ThrottleSchedule.Parse(schedule, "throttle-upload-schedule"), Throws.InstanceOf<UserInformationException>()
            .With.Message.Contains("throttle-upload-schedule"));

    [Test]
    [Category("Targeted")]
    public void AnEmptyScheduleIsNone()
    {
        Assert.That(ThrottleSchedule.Parse(null, "x"), Is.Null);
        Assert.That(ThrottleSchedule.Parse(" ", "x"), Is.Null);
        Assert.That(ThrottleSchedule.Parse(";", "x"), Is.Null);
    }

    [Test]
    [Category("Targeted")]
    [TestCase(0, 0, 0)]
    [TestCase(0, 100, 100)]
    [TestCase(100, 0, 100)]
    [TestCase(100, 50, 50)]
    [TestCase(50, 100, 50)]
    public void TheLowerLimitApplies(long a, long b, long expected)
        => Assert.That(ThrottleSchedule.Combine(a, b), Is.EqualTo(expected));

    /// <summary>
    /// Collects the messages that tell which limit a schedule set
    /// </summary>
    private sealed class ThrottleLog : ILogDestination
    {
        public readonly ConcurrentQueue<string> Applied = new();

        public void WriteMessage(LogEntry entry)
        {
            if (entry.Id?.EndsWith("ThrottleScheduleApplied") == true)
                Applied.Enqueue(entry.FormattedMessage);
        }
    }

    /// <summary>
    /// A window that holds the time it is now, of two hours, written as the option takes it
    /// </summary>
    private static string WindowAroundNow(string size)
    {
        var now = DateTime.Now;
        return $"{now.AddHours(-1):HH\\:mm}-{now.AddHours(1):HH\\:mm}={size}";
    }

    [Test]
    [Category("Targeted")]
    public async Task ABackupUploadsAtTheLimitOfTheWindowItRunsInAsync()
    {
        var data = new byte[400 * 1024];
        new Random(1).NextBytes(data);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "a.bin"), data);

        var options = new Dictionary<string, string?>(TestOptions)
        {
            ["throttle-upload-schedule"] = WindowAroundNow("100KB"),
            ["no-encryption"] = "true",
        };

        var log = new ThrottleLog();
        var watch = Stopwatch.StartNew();
        using (Log.StartScope(log, LogMessageType.Information))
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        watch.Stop();

        Assert.Multiple(() =>
        {
            // The size is written in the number format of the system, which differs between them
            Assert.That(log.Applied, Has.Some.Contains("upload limit is now " + Library.Utility.Utility.FormatSizeString(100 * 1024) + "/s"));
            // 400 KB of random data does not compress, so at 100 KB/s the upload takes about
            // four seconds; without the limit it takes a fraction of a second
            Assert.That(watch.Elapsed, Is.GreaterThan(TimeSpan.FromSeconds(2)), "the upload was not slowed down");
        });
    }

    [Test]
    [Category("Targeted")]
    public async Task AScheduleThatCannotBeReadStopsTheOperationAsync()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");
        var options = new Dictionary<string, string?>(TestOptions) { ["throttle-download-schedule"] = "whenever=1MB" };

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        Assert.That(async () => await c.BackupAsync([DATAFOLDER]), Throws.InstanceOf<UserInformationException>()
            .With.Message.Contains("throttle-download-schedule"));
    }
}
