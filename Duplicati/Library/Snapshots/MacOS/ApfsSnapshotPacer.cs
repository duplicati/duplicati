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
using System.Threading;

namespace Duplicati.Library.Snapshots.MacOS;

/// <summary>
/// Makes the APFS snapshots of the process one at a time, each in a later second than the one before.
/// <c>tmutil localsnapshot</c> names a snapshot after the second it is made in, so two snapshots of a
/// volume made in the same second are the same snapshot: the second one cannot be mounted, and
/// removing either removes the snapshot of the other one too.
/// </summary>
internal static class ApfsSnapshotPacer
{
    /// <summary>
    /// The lock that lets one snapshot be made at a time
    /// </summary>
    private static readonly object _lock = new();

    /// <summary>
    /// The time the last snapshot was made by, or <see cref="DateTime.MinValue"/>
    /// </summary>
    private static DateTime _lastFinished = DateTime.MinValue;

    /// <summary>
    /// The longest wait for the next second
    /// </summary>
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Makes a snapshot once no other snapshot is being made, and not in the second the last one was made in
    /// </summary>
    /// <typeparam name="T">The result of making the snapshot</typeparam>
    /// <param name="create">Makes the snapshot</param>
    /// <returns>The result of <paramref name="create"/></returns>
    public static T Run<T>(Func<T> create)
        => Run(create, () => DateTime.UtcNow, Thread.Sleep);

    /// <summary>
    /// Makes a snapshot like <see cref="Run{T}(Func{T})"/>, with a clock and a wait that tests can replace
    /// </summary>
    /// <typeparam name="T">The result of making the snapshot</typeparam>
    /// <param name="create">Makes the snapshot</param>
    /// <param name="utcNow">Gives the current time</param>
    /// <param name="sleep">Waits for a time</param>
    /// <returns>The result of <paramref name="create"/></returns>
    internal static T Run<T>(Func<T> create, Func<DateTime> utcNow, Action<TimeSpan> sleep)
    {
        lock (_lock)
        {
            // The snapshot gets the second it is made in, which is at most the second the last one
            // finished in, so start in a later second than that
            var nextSecond = TruncateToSecond(_lastFinished).AddSeconds(1);
            var now = utcNow();
            // A wait longer than that means the clock was set back, and the next second is not coming soon
            if (nextSecond - now <= MaxWait)
                for (; now < nextSecond; now = utcNow())
                    sleep(nextSecond - now);

            try
            {
                return create();
            }
            finally
            {
                _lastFinished = utcNow();
            }
        }
    }

    /// <summary>
    /// Forgets the last snapshot, so tests start from the same state
    /// </summary>
    internal static void Reset()
    {
        lock (_lock)
            _lastFinished = DateTime.MinValue;
    }

    /// <summary>
    /// Removes the part of a time below a second
    /// </summary>
    /// <param name="time">The time</param>
    /// <returns>The time at the start of its second</returns>
    private static DateTime TruncateToSecond(DateTime time)
        => time == DateTime.MinValue ? time : new DateTime(time.Ticks - time.Ticks % TimeSpan.TicksPerSecond, time.Kind);
}
