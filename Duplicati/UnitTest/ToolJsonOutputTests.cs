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
using System.CommandLine;
using System.Linq;
using System.Text.Json;
using Duplicati.CommandLine.ServerUtil;
using Duplicati.Library.UsageReporter;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Pins the JSON written by the command line output and the usage reporter, as other programs read it
/// </summary>
[TestFixture]
public class ToolJsonOutputTests
{
    /// <summary>
    /// Characters that serializers may escape differently
    /// </summary>
    private const string SPECIAL = "日本 é <a href=\"x\">&'+ C:\\dir\t\n";

    /// <summary>
    /// The text SPECIAL is written as
    /// </summary>
    private const string SPECIAL_JSON = "日本 é <a href=\\\"x\\\">&'+ C:\\\\dir\\t\\n";

    private static string GetOutput(Action<OutputInterceptor> setup)
    {
        var output = new OutputInterceptor(true, new RootCommand().Parse([]));
        output.SetCommand("list-backups");
        setup(output);
        return output.GetSerializedResult()!.Replace("\r\n", "\n");
    }

    private static string AfterHeader(string json)
        => json.Substring(json.IndexOf("  \"Command\"", StringComparison.Ordinal));

    [Test]
    [Category("ServerUtil")]
    public void CommandOutputKeepsItsFormat()
    {
        var json = GetOutput(output =>
        {
            output.AppendConsoleMessage(SPECIAL);
            output.AppendExceptionMessage("Failed: " + SPECIAL);
            output.AppendCustomObject("Nothing", null);
            output.AppendCustomObject("healthy", true);
            output.AppendCustomObject("Backups", new[]
            {
                new
                {
                    Id = "1",
                    Name = (string?)null,
                    Paths = new[] { SPECIAL },
                    Empty = Array.Empty<string>(),
                    Created = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                    Precise = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1230000),
                    Unspecified = new DateTime(2026, 1, 2, 3, 4, 5),
                    Offset = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(9)),
                    Size = 12345678901L,
                    Day = DayOfWeek.Friday
                }
            });
            output.ExitCode = 3;
            output.SetResult(true);
        });

        Assert.AreEqual("""
              "Command": "list-backups",
              "Success": true,
              "ExitCode": 3,
              "Messages": [
                "@"
              ],
              "Exceptions": [
                "Failed: @"
              ],
              "Nothing": "",
              "healthy": true,
              "Backups": [
                {
                  "Id": "1",
                  "Name": null,
                  "Paths": [
                    "@"
                  ],
                  "Empty": [],
                  "Created": "2026-01-02T03:04:05Z",
                  "Precise": "2026-01-02T03:04:05.123Z",
                  "Unspecified": "2026-01-02T03:04:05",
                  "Offset": "2026-01-02T03:04:05+09:00",
                  "Size": 12345678901,
                  "Day": 5
                }
              ]
            }
            """.Replace("\r\n", "\n").Replace("@", SPECIAL_JSON), AfterHeader(json));
    }

    [Test]
    [Category("ServerUtil")]
    public void CommandOutputHasTimestamps()
    {
        using var doc = JsonDocument.Parse(GetOutput(output => output.AppendConsoleMessage("smile \U0001F600")));
        Assert.AreEqual("Timestamp,UnixTimestamp,Command,Success,ExitCode,Messages,Exceptions",
            string.Join(",", doc.RootElement.EnumerateObject().Select(x => x.Name)));
        Assert.IsTrue(DateTimeOffset.TryParse(doc.RootElement.GetProperty("Timestamp").GetString(), out var time));
        Assert.AreEqual(time.ToUnixTimeSeconds(), doc.RootElement.GetProperty("UnixTimestamp").GetInt64());
        Assert.AreEqual("smile \U0001F600", doc.RootElement.GetProperty("Messages")[0].GetString());
    }

    [Test]
    [Category("Utility")]
    public void UsageReportKeepsItsFormat()
    {
        var set = new ReportSet
        {
            ReporterID = "id",
            OSType = "Windows",
            OSVersion = null,
            CLRVersion = ".Net 10",
            PackageTypeId = "pkg",
            AppName = "Duplicati",
            AppVersion = "1.0",
            SetID = "set",
            Assembly = null
        };
        set.Items.Add(new ReportItem(ReportType.Information, null, "name", null) { TimeStamp = 5 });
        set.Items.Add(new ReportItem(ReportType.Crash, 7, null, SPECIAL) { TimeStamp = 6 });

        Assert.AreEqual(
            """{"uid":"id","ostype":"Windows","osversion":null,"clrversion":".Net 10","pkgid":"pkg","appname":"Duplicati","appversion":"1.0","setid":"set","assembly":null,"items":["""
            + """{"timestamp":5,"type":"Information","name":"name"},"""
            + """{"timestamp":6,"type":"Crash","count":7,"data":"@"}]}""".Replace("@", SPECIAL_JSON),
            EventProcessor.SerializeReport(set));
    }
}
