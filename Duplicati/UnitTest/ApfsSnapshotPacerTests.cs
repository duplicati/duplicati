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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Snapshots.MacOS;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that APFS snapshots are made one at a time, each in its own second,
/// as snapshots made in the same second are the same snapshot
/// </summary>
[TestFixture]
[NonParallelizable]
public class ApfsSnapshotPacerTests
{
    [SetUp]
    public void SetUp() => ApfsSnapshotPacer.Reset();

    [TearDown]
    public void TearDown() => ApfsSnapshotPacer.Reset();

    [Test]
    public void TheNextSnapshotWaitsForTheNextSecond()
    {
        var now = new DateTime(2026, 12, 12, 13, 40, 22, 300, DateTimeKind.Utc);
        var waits = new List<TimeSpan>();
        var made = new List<DateTime>();

        ApfsSnapshotPacer.Run(() => { made.Add(now); now = now.AddMilliseconds(400); return 0; }, () => now, w => { waits.Add(w); now += w; });
        ApfsSnapshotPacer.Run(() => { made.Add(now); return 0; }, () => now, w => { waits.Add(w); now += w; });

        Assert.That(waits, Is.EqualTo(new[] { TimeSpan.FromMilliseconds(300) }), "The second snapshot did not wait for the second after the first one finished");
        Assert.That(made[1], Is.EqualTo(new DateTime(2026, 12, 12, 13, 40, 23, DateTimeKind.Utc)));
    }

    [Test]
    public void ASnapshotInALaterSecondDoesNotWait()
    {
        var now = new DateTime(2026, 12, 12, 13, 40, 22, 900, DateTimeKind.Utc);
        var waits = new List<TimeSpan>();

        ApfsSnapshotPacer.Run(() => 0, () => now, w => waits.Add(w));
        now = now.AddMilliseconds(200);
        ApfsSnapshotPacer.Run(() => 0, () => now, w => waits.Add(w));

        Assert.That(waits, Is.Empty);
    }

    [Test]
    public void AClockThatWasSetBackDoesNotMakeTheSnapshotWait()
    {
        var now = new DateTime(2026, 12, 12, 13, 40, 22, DateTimeKind.Utc);
        var waits = new List<TimeSpan>();

        ApfsSnapshotPacer.Run(() => 0, () => now, w => waits.Add(w));
        now = now.AddHours(-1);
        ApfsSnapshotPacer.Run(() => 0, () => now, w => waits.Add(w));

        Assert.That(waits, Is.Empty);
    }

    [Test]
    public void AFailedSnapshotStillCountsForTheSecond()
    {
        var now = new DateTime(2026, 12, 12, 13, 40, 22, 500, DateTimeKind.Utc);
        var waits = new List<TimeSpan>();

        Assert.Throws<InvalidOperationException>(() => ApfsSnapshotPacer.Run<int>(() => throw new InvalidOperationException(), () => now, w => { waits.Add(w); now += w; }));
        ApfsSnapshotPacer.Run(() => 0, () => now, w => { waits.Add(w); now += w; });

        Assert.That(waits, Is.EqualTo(new[] { TimeSpan.FromMilliseconds(500) }));
    }

    [Test]
    public void SnapshotsStartedTogetherAreMadeOneAtATimeInDifferentSeconds()
    {
        var running = 0;
        var overlapped = false;
        var spans = new List<(DateTime Start, DateTime End)>();
        using var start = new Barrier(3);

        var tasks = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            start.SignalAndWait();
            ApfsSnapshotPacer.Run(() =>
            {
                if (Interlocked.Increment(ref running) > 1)
                    overlapped = true;
                var begin = DateTime.UtcNow;
                Thread.Sleep(50);
                lock (spans)
                    spans.Add((begin, DateTime.UtcNow));
                Interlocked.Decrement(ref running);
                return 0;
            });
        })).ToArray();
        Task.WaitAll(tasks);

        Assert.That(overlapped, Is.False, "Two snapshots were made at the same time");
        var ordered = spans.OrderBy(x => x.Start).ToList();
        for (var i = 1; i < ordered.Count; i++)
            Assert.That(ordered[i].Start.Ticks / TimeSpan.TicksPerSecond, Is.GreaterThan(ordered[i - 1].End.Ticks / TimeSpan.TicksPerSecond),
                $"Snapshot {i} started in the second the one before it finished in");
    }
}
