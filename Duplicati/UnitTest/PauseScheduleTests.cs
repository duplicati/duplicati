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
using System.Reflection;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Library.Utility;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.WebserverCore.Exceptions;
using Duplicati.WebserverCore.Services.Settings;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The windows of time that a schedule is written in, as the pause schedule uses them
/// </summary>
public class TimeWindowTests
{
    /// <summary>
    /// Monday 30 November 2026, at midnight
    /// </summary>
    private static readonly DateTime Monday = new DateTime(2026, 11, 30);

    [Test]
    public void AWindowHoldsTheTimesInItOnTheDaysItStarts()
    {
        var w = TimeWindow.Parse("Mon-Fri 08:00-18:00");
        Assert.That(Monday.DayOfWeek, Is.EqualTo(DayOfWeek.Monday));
        Assert.That(w.Holds(Monday.AddHours(8)), Is.True);
        Assert.That(w.Holds(Monday.AddHours(17.99)), Is.True);
        Assert.That(w.Holds(Monday.AddHours(18)), Is.False);
        Assert.That(w.Holds(Monday.AddHours(7.99)), Is.False);
        // Saturday
        Assert.That(w.Holds(Monday.AddDays(5).AddHours(9)), Is.False);
    }

    [Test]
    public void AWindowPastMidnightEndsTheNextDay()
    {
        var w = TimeWindow.Parse("Fri 22:00-06:00");
        var friday = Monday.AddDays(4);
        Assert.That(w.Holds(friday.AddHours(23)), Is.True);
        // Saturday morning, in the window that started on Friday
        Assert.That(w.Holds(friday.AddHours(29)), Is.True);
        // Friday morning, the window started on Thursday is not there
        Assert.That(w.Holds(friday.AddHours(5)), Is.False);
        Assert.That(w.EndAfter(friday.AddHours(23)), Is.EqualTo(friday.AddHours(30)));
        Assert.That(w.EndAfter(friday.AddHours(29)), Is.EqualTo(friday.AddHours(30)));
    }

    [Test]
    public void TheEndFollowsWindowsThatJoin()
    {
        var windows = new[] { TimeWindow.Parse("Mon-Fri 22:00-06:00"), TimeWindow.Parse("06:00-08:00") };
        Assert.That(TimeWindow.EndOfWindows(windows, Monday.AddHours(23)), Is.EqualTo(Monday.AddHours(32)));
        Assert.That(TimeWindow.EndOfWindows(windows, Monday.AddHours(12)), Is.Null);
    }

    [Test]
    public void AScheduleThatIsAlwaysOnEndsAfterAWeek()
    {
        var windows = new[] { TimeWindow.Parse("00:00-12:00"), TimeWindow.Parse("12:00-00:00") };
        Assert.That(TimeWindow.EndOfWindows(windows, Monday.AddHours(1)), Is.EqualTo(Monday.AddDays(7).AddHours(1)));
    }

    [TestCase("08:00")]
    [TestCase("08:00-08:00")]
    [TestCase("Xyz 08:00-09:00")]
    [TestCase("Mon 25:00-09:00")]
    public void TextThatIsNotAWindowIsRejected(string text)
    {
        Assert.Throws<FormatException>(() => TimeWindow.Parse(text));
    }

    [Test]
    public void AScheduleIsWindowsSeparatedWithSemicolons()
    {
        Assert.That(LiveControls.ParsePauseSchedule("Mon-Fri 08:00-18:00; Sat,Sun 10:00-12:00;"), Has.Count.EqualTo(2));
        Assert.That(LiveControls.ParsePauseSchedule(null!), Is.Empty);
        Assert.That(LiveControls.ParsePauseSchedule(" "), Is.Empty);
    }
}

/// <summary>
/// The server pauses when a window of the pause schedule starts
/// </summary>
public class LiveControlsPauseScheduleTests
{
    /// <summary>
    /// Monday 30 November 2026, at midnight UTC
    /// </summary>
    private static readonly DateTime Monday = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc);

    private string _folder = null!;
    private Connection _connection = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"duplicati-pause-schedule-{Guid.NewGuid()}");
        Directory.CreateDirectory(_folder);
        var databasePath = Path.Combine(_folder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var db = await SQLiteLoader.LoadConnectionAsync(databasePath);
        DatabaseUpgrader.UpgradeDatabase(db, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(db, true, null, _folder, () => { });
        _connection.ApplicationSettings.Timezone = TimeZoneInfo.Utc;
    }

    [TearDown]
    public void TearDown()
    {
        _connection.Dispose();
        try { Directory.Delete(_folder, true); } catch { }
    }

    /// <summary>
    /// The time left of the pause, measured from the time the test gave
    /// </summary>
    private static TimeSpan PauseLeft(LiveControls liveControls)
        => liveControls.EstimatedPauseEnd - DateTime.UtcNow;

    [Test]
    public void TheServerPausesUntilTheWindowEnds()
    {
        _connection.ApplicationSettings.PauseSchedule = "Mon-Fri 08:00-18:00";
        var liveControls = new LiveControls(_connection);

        Assert.That(liveControls.ApplyPauseSchedule(Monday.AddHours(9)), Is.True);
        Assert.That(liveControls.State, Is.EqualTo(LiveControls.LiveControlState.Paused));
        Assert.That(liveControls.TransfersPaused, Is.False);
        Assert.That(PauseLeft(liveControls), Is.EqualTo(TimeSpan.FromHours(9)).Within(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public void TheServerRunsOutsideTheWindows()
    {
        _connection.ApplicationSettings.PauseSchedule = "Mon-Fri 08:00-18:00";
        var liveControls = new LiveControls(_connection);

        Assert.That(liveControls.ApplyPauseSchedule(Monday.AddHours(19)), Is.False);
        Assert.That(liveControls.State, Is.EqualTo(LiveControls.LiveControlState.Running));
    }

    [Test]
    public void AResumeInTheWindowLastsUntilTheNextWindow()
    {
        _connection.ApplicationSettings.PauseSchedule = "Mon-Fri 08:00-18:00";
        var liveControls = new LiveControls(_connection);

        Assert.That(liveControls.ApplyPauseSchedule(Monday.AddHours(9)), Is.True);
        liveControls.Resume();
        Assert.That(liveControls.ApplyPauseSchedule(Monday.AddHours(10)), Is.False);
        Assert.That(liveControls.State, Is.EqualTo(LiveControls.LiveControlState.Running));

        // Tuesday's window pauses again
        Assert.That(liveControls.ApplyPauseSchedule(Monday.AddHours(19)), Is.False);
        Assert.That(liveControls.ApplyPauseSchedule(Monday.AddHours(32)), Is.True);
        Assert.That(liveControls.State, Is.EqualTo(LiveControls.LiveControlState.Paused));
    }

    [Test]
    public void APauseUntilResumedIsKept()
    {
        _connection.ApplicationSettings.PauseSchedule = "Mon-Fri 08:00-18:00";
        var liveControls = new LiveControls(_connection);
        liveControls.Pause(true);

        Assert.That(liveControls.ApplyPauseSchedule(Monday.AddHours(9)), Is.False);
        Assert.That(liveControls.EstimatedPauseEnd.Ticks, Is.Zero);
        Assert.That(liveControls.TransfersPaused, Is.True);
    }

    [Test]
    public void AShorterPauseIsMadeAsLongAsTheWindowAndKeepsTransfersPaused()
    {
        _connection.ApplicationSettings.PauseSchedule = "Mon-Fri 08:00-18:00";
        var liveControls = new LiveControls(_connection);
        liveControls.Pause(TimeSpan.FromMinutes(5), true);

        Assert.That(liveControls.ApplyPauseSchedule(Monday.AddHours(9)), Is.True);
        Assert.That(PauseLeft(liveControls), Is.EqualTo(TimeSpan.FromHours(9)).Within(TimeSpan.FromMinutes(1)));
        Assert.That(liveControls.TransfersPaused, Is.True);
    }

    [Test]
    public void AScheduleThatIsNotValidIsNotUsed()
    {
        _connection.ApplicationSettings.PauseSchedule = "Mon-Fri 08:00";
        var liveControls = new LiveControls(_connection);

        Assert.That(liveControls.ApplyPauseSchedule(Monday.AddHours(9)), Is.False);
        Assert.That(liveControls.State, Is.EqualTo(LiveControls.LiveControlState.Running));
    }

    [Test]
    public void TheWindowIsInTheServerTimezone()
    {
        // Tokyo is nine hours ahead of UTC, so 09:00 there is midnight UTC
        _connection.ApplicationSettings.Timezone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        _connection.ApplicationSettings.PauseSchedule = "Mon 08:00-18:00";
        var liveControls = new LiveControls(_connection);

        Assert.That(liveControls.ApplyPauseSchedule(Monday), Is.True);
        Assert.That(PauseLeft(liveControls), Is.EqualTo(TimeSpan.FromHours(9)).Within(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public void AnEndInTheSkippedHourIsMovedPastIt()
    {
        // Berlin moves the clocks from 02:00 to 03:00 on 29 March 2026, so 02:30 does not exist
        _connection.ApplicationSettings.Timezone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        _connection.ApplicationSettings.PauseSchedule = "01:00-02:30";
        var liveControls = new LiveControls(_connection);

        // 01:30 in Berlin, an hour ahead of UTC before the change
        var utcNow = new DateTime(2026, 3, 29, 0, 30, 0, DateTimeKind.Utc);
        Assert.That(liveControls.ApplyPauseSchedule(utcNow), Is.True);
        // 03:30 after the change is 01:30 UTC
        Assert.That(PauseLeft(liveControls), Is.EqualTo(TimeSpan.FromHours(1)).Within(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public void APauseLongerThanADayIsNotEndedByTheTimer()
    {
        var liveControls = new LiveControls(_connection);
        liveControls.Pause(TimeSpan.FromHours(62), false);

        // The timer waits at most a day; this is the tick it makes then
        var tick = typeof(LiveControls).GetMethod("m_waitTimer_Tick", BindingFlags.NonPublic | BindingFlags.Instance)!;
        tick.Invoke(liveControls, [liveControls]);

        Assert.That(liveControls.State, Is.EqualTo(LiveControls.LiveControlState.Paused));
        Assert.That(PauseLeft(liveControls), Is.EqualTo(TimeSpan.FromHours(62)).Within(TimeSpan.FromMinutes(1)));
    }

    [Test]
    public void APauseThatHasEndedIsEndedByTheTimer()
    {
        var liveControls = new LiveControls(_connection);
        liveControls.Pause(TimeSpan.FromMilliseconds(200), false);
        var tick = typeof(LiveControls).GetMethod("m_waitTimer_Tick", BindingFlags.NonPublic | BindingFlags.Instance)!;
        tick.Invoke(liveControls, [liveControls]);

        Assert.That(liveControls.State, Is.EqualTo(LiveControls.LiveControlState.Running));
    }

    [Test]
    public void TheSettingsRejectAScheduleThatIsNotValid()
    {
        var service = new SettingsService(_connection, null!);

        Assert.Throws<BadRequestException>(() => service.PatchSettingMasked("pause-schedule", "Mon-Fri 08:00"));
        Assert.Throws<BadRequestException>(() => service.PatchSettingsMasked(new Dictionary<string, object?> { ["pause-schedule"] = "Mon 08:00-08:00" }));
        Assert.That(_connection.ApplicationSettings.PauseSchedule, Is.Null.Or.Empty);

        service.PatchSettingsMasked(new Dictionary<string, object?> { ["pause-schedule"] = "Mon-Fri 08:00-18:00" });
        Assert.That(_connection.ApplicationSettings.PauseSchedule, Is.EqualTo("Mon-Fri 08:00-18:00"));
    }
}
