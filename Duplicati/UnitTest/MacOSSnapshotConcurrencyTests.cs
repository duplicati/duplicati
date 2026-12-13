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
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Snapshots;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Makes real APFS snapshots. Needs macOS, root, and full disk access for the process
/// that runs the tests, so it only runs where those are given.
/// </summary>
[TestFixture]
[Platform("MacOsX")]
[SupportedOSPlatform("macOS")]
[NonParallelizable]
public class MacOSSnapshotConcurrencyTests
{
    [DllImport("libc")]
    private static extern uint geteuid();

    // Two backups of the same volume that start together each need their own snapshot. Made in
    // the same second, they were the same snapshot: one could not be mounted, and its cleanup
    // removed the snapshot of the other one, which then read an empty folder.
    [Test]
    public void TwoSnapshotsOfAVolumeMadeTogetherBothReadTheFiles()
    {
        Assume.That(geteuid(), Is.EqualTo(0u), "Making APFS snapshots needs root");

        // The temporary folder is under /var, a link to /private/var, which the snapshot does not resolve
        var folder = Path.Combine("/Users/Shared", $"duplicati-apfs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "marker.txt"), "marker");
        var snapshots = new MacOSSnapshot?[2];
        try
        {
            using var start = new Barrier(2);
            var tasks = Enumerable.Range(0, 2).Select(i => Task.Run(() =>
            {
                start.SignalAndWait();
                snapshots[i] = new MacOSSnapshot([folder], [], false);
            })).ToArray();
            Assert.DoesNotThrow(() => Task.WaitAll(tasks));

            foreach (var snapshot in snapshots)
                Assert.That(File.ReadAllText(Path.Combine(snapshot!.ConvertToSnapshotPath(folder), "marker.txt")), Is.EqualTo("marker"));

            // The task that started first finishes while the other one still reads
            snapshots[0]!.Dispose();
            snapshots[0] = null;
            Assert.That(File.ReadAllText(Path.Combine(snapshots[1]!.ConvertToSnapshotPath(folder), "marker.txt")), Is.EqualTo("marker"),
                "Removing one snapshot removed the other one");
        }
        finally
        {
            foreach (var snapshot in snapshots)
                snapshot?.Dispose();
            Directory.Delete(folder, true);
        }
    }
}
