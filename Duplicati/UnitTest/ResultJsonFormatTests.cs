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


using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.ResultSerialization;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Pins what the JSON reports and the result in the job log hold, as other programs read them
/// </summary>
[TestFixture]
[Category("Serialization")]
public class ResultJsonFormatTests
{
    private static JsonElement Report(object? result, Exception? exception = null)
    {
        using var doc = JsonDocument.Parse(new JsonFormatSerializer().Serialize(result, exception, ["a line"], new Dictionary<string, string> { ["key"] = "value" }));
        return doc.RootElement.Clone();
    }

    private static JsonElement Logged(IBasicResults result)
    {
        using var doc = JsonDocument.Parse(new JsonFormatSerializer().SerializeResults(result));
        return doc.RootElement.Clone();
    }

    [Test]
    public void TheReportHasFourParts()
    {
        var report = Report(null, new InvalidOperationException("it failed"));
        Assert.That(report.EnumerateObject().Select(x => x.Name), Is.EqualTo(new[] { "Data", "Extra", "LogLines", "Exception" }));
        Assert.That(report.GetProperty("Data").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(report.GetProperty("Extra").GetProperty("key").GetString(), Is.EqualTo("value"));
        Assert.That(report.GetProperty("LogLines")[0].GetString(), Is.EqualTo("a line"));
        Assert.That(report.GetProperty("Exception").GetString(), Is.EqualTo("System.InvalidOperationException: it failed"));
    }

    [Test]
    public void AnExceptionAsTheResultIsWrittenAsText()
        => Assert.That(Report(new InvalidOperationException("it failed")).GetProperty("Data").GetString(), Is.EqualTo("System.InvalidOperationException: it failed"));

    [Test]
    public void NestedResultsAreWrittenByTheirActualType()
    {
        var result = new BackupResults();
        result.TestResults = new TestResults(result);
        ((TestResults)result.TestResults).AddResult("volume", [new KeyValuePair<TestEntryStatus, string>(TestEntryStatus.Missing, "日本 \"x\"")]);

        var test = Report(result).GetProperty("Data").GetProperty("TestResults");
        Assert.That(test.GetProperty("MainOperation").GetString(), Is.EqualTo("Test"));
        Assert.That(test.GetProperty("VerificationsActualLength").GetInt64(), Is.EqualTo(1));

        var entry = test.GetProperty("Verifications")[0];
        Assert.That(entry.GetProperty("Key").GetString(), Is.EqualTo("volume"));
        Assert.That(entry.GetProperty("Value")[0].GetProperty("Key").GetString(), Is.EqualTo("Missing"));
        Assert.That(entry.GetProperty("Value")[0].GetProperty("Value").GetString(), Is.EqualTo("日本 \"x\""));
    }

    [Test]
    public void TheBackendStatisticsOnlyHoldTheNumbers()
    {
        var result = new BackupResults();
        result.BackendWriter.UploadCompleted = _ => { };
        result.BackendWriter.KnownFileCount = 5;

        foreach (var root in new[] { Logged(result), Report(result).GetProperty("Data") })
        {
            var stats = root.GetProperty("BackendStatistics");
            Assert.That(stats.GetProperty("KnownFileCount").GetInt64(), Is.EqualTo(5));
            foreach (var name in new[] { "UploadCompleted", "BackendStatistics", "MainOperation", "BeginTime", "EndTime", "Duration" })
                Assert.That(stats.TryGetProperty(name, out _), Is.False, name);
        }
    }

    [Test]
    public void OnlyTheJobLogHoldsTheMessages()
    {
        var result = new BackupResults();
        result.WriteMessage(new Library.Logging.LogEntry("something is wrong", [], Library.Logging.LogMessageType.Warning, "tag", "id", null));

        Assert.That(Logged(result).GetProperty("Warnings")[0].GetString(), Does.Contain("something is wrong"));
        Assert.That(Report(result).GetProperty("Data").TryGetProperty("Warnings", out _), Is.False);
        Assert.That(Report(result).GetProperty("Data").GetProperty("WarningsActualLength").GetInt64(), Is.EqualTo(1));
    }

    [Test]
    public void CountersThatAreZeroCanBeLeftOut()
    {
        var result = new RestoreResults();
        Assert.That(Logged(result).TryGetProperty(nameof(RestoreResults.CachePressureEvictions), out _), Is.False);

        result.CachePressureEvictions = 3;
        Assert.That(Logged(result).GetProperty(nameof(RestoreResults.CachePressureEvictions)).GetInt64(), Is.EqualTo(3));
    }

    [Test]
    public void TimesKeepTheirFormat()
    {
        var result = new BackupResults
        {
            BeginTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            EndTime = new DateTime(2026, 1, 3, 4, 5, 6, DateTimeKind.Utc).AddMilliseconds(120)
        };

        var logged = Logged(result);
        Assert.That(logged.GetProperty("BeginTime").GetString(), Is.EqualTo("2026-01-02T03:04:05Z"));
        Assert.That(logged.GetProperty("EndTime").GetString(), Is.EqualTo("2026-01-03T04:05:06.12Z"));
        Assert.That(logged.GetProperty("Duration").GetString(), Is.EqualTo("1.01:01:01.1200000"));

        var reduced = (Dictionary<string, object?>)ReducedResultView.Create(result)!;
        Assert.That(reduced["BeginTime"], Is.EqualTo("2026-01-02T03:04:05.0000000Z"));
        Assert.That(reduced["Duration"], Is.EqualTo("1.01:01:01.1200000"));
        Assert.That(reduced["MainOperation"], Is.EqualTo("Backup"));
    }
}
