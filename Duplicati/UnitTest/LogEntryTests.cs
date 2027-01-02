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
using System.Globalization;
using Duplicati.Library.Logging;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// The timestamp at the start of a log line must carry the full UTC offset,
    /// including its minutes, so zones such as UTC+05:30 are not shown as +05.
    /// </summary>
    [TestFixture]
    [Category("Targeted")]
    public class LogEntryTests
    {
        [Test]
        public void LogLineTimestampIncludesOffsetMinutes()
        {
            var when = new DateTime(2026, 12, 31, 15, 10, 33, DateTimeKind.Utc);
            var entry = new LogEntry("message", null, LogMessageType.Warning, "Tag", "Id", null) { When = when };

            var line = entry.ToString();

            // The first 26 characters are "yyyy-MM-dd HH:mm:ss +hh:mm" in local time.
            Assert.That(line.Substring(19, 7), Does.Match(@"^ [+-]\d{2}:\d{2}$"), line);
            var parsed = DateTimeOffset.ParseExact(
                line.Substring(0, 26),
                "yyyy-MM-dd HH:mm:ss zzz",
                CultureInfo.InvariantCulture);
            Assert.That(parsed.UtcDateTime, Is.EqualTo(when));
        }
    }
}
