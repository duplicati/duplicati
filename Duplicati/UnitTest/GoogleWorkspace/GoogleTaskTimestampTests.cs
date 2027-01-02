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
using Duplicati.Proprietary.GoogleWorkspace.SourceItems;
using NUnit.Framework;
using GTask = Google.Apis.Tasks.v1.Data.Task;

namespace Duplicati.UnitTest.GoogleWorkspace;

/// <summary>
/// The timestamps reported for the tasks of a task list
/// </summary>
public class GoogleTaskTimestampTests
{
    private static TaskSourceEntry Entry(string? updated)
        => new("list", new GTask { Id = "t1", Title = "Buy milk", Updated = updated });

    [TestCase("2026-07-01T12:34:56.000Z")]
    [TestCase("2026-07-01T14:34:56.000+02:00")]
    [Category("GoogleWorkspace")]
    public void UpdatedIsReportedInUtc(string updated)
    {
        var expected = new DateTime(2026, 7, 1, 12, 34, 56, DateTimeKind.Utc);
        var entry = Entry(updated);

        Assert.That(entry.LastModificationUtc, Is.EqualTo(expected));
        Assert.That(entry.CreatedUtc, Is.EqualTo(expected));

        // The comparison above ignores the kind, and passes for a local time on a machine that runs in UTC
        Assert.That(entry.LastModificationUtc.Kind, Is.EqualTo(DateTimeKind.Utc));
        Assert.That(entry.CreatedUtc.Kind, Is.EqualTo(DateTimeKind.Utc));
    }

    [TestCase(null)]
    [TestCase("")]
    [Category("GoogleWorkspace")]
    public void ATaskWithoutUpdatedGetsTheEpoch(string? updated)
    {
        var entry = Entry(updated);

        Assert.That(entry.LastModificationUtc, Is.EqualTo(DateTime.UnixEpoch));
        Assert.That(entry.CreatedUtc, Is.EqualTo(DateTime.UnixEpoch));
    }
}
