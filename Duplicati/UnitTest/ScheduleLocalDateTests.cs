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
using Duplicati.Server;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A monthly or yearly schedule keeps its local date and time of day, also when
/// the date is another one in UTC
/// </summary>
[TestFixture]
[Category("Utility")]
public class ScheduleLocalDateTests
{
    /// <summary>
    /// Returns the UTC time of a local time
    /// </summary>
    private static DateTime Utc(string local, TimeZoneInfo tz)
        => TimeZoneInfo.ConvertTimeToUtc(DateTime.Parse(local, System.Globalization.CultureInfo.InvariantCulture), tz);

    [TestCase("Asia/Tokyo", "1M", "2027-03-01T00:00:00", "2027-04-01T00:00:00")]
    [TestCase("Asia/Tokyo", "1M", "2027-02-01T03:00:00", "2027-03-01T03:00:00")]
    [TestCase("Asia/Tokyo", "1Y", "2028-03-01T03:00:00", "2029-03-01T03:00:00")]
    [TestCase("Europe/Berlin", "1M", "2027-03-01T00:30:00", "2027-04-01T00:30:00")]
    [TestCase("America/New_York", "1M", "2027-02-28T22:00:00", "2027-03-28T22:00:00")]
    [TestCase("America/New_York", "1M", "2027-01-31T22:00:00", "2027-02-28T22:00:00")]
    [TestCase("UTC", "1M", "2027-03-01T00:00:00", "2027-04-01T00:00:00")]
    public void TheLocalDateIsKept(string zone, string repeat, string start, string expected)
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById(zone);
        var from = Utc(start, tz);

        Assert.That(Scheduler.GetNextValidTime(from, from.AddSeconds(1), repeat, null, tz), Is.EqualTo(Utc(expected, tz)));
    }

    [Test]
    public void AMonthlyScheduleStaysOnTheFirstForTwoYears()
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var next = Utc("2027-01-01T00:30:00", tz);
        for (var i = 0; i < 24; i++)
        {
            next = Scheduler.GetNextValidTime(next, next.AddSeconds(1), "1M", null, tz);
            var local = TimeZoneInfo.ConvertTimeFromUtc(next, tz);
            Assert.That((local.Day, local.Hour, local.Minute), Is.EqualTo((1, 0, 30)), $"Run {i + 1} is at {local:s}");
        }
    }
}
