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
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Speed limits for networks (#866)
/// </summary>
public class ThrottleNetworksTests : BasicSetupHelper
{
    private const string Home = "14007D010203";
    private const string Work = "00AABBCCDDEE";

    [Test]
    [Category("Targeted")]
    [TestCase("14-00-7D-01-02-03=300KB", Home, 300L * 1024)]
    [TestCase("14:00:7d:01:02:03=300KB", Home, 300L * 1024)]
    [TestCase("14:0:7d:1:2:3=300", Home, 300L * 1024)] // as macOS writes it, and kilobytes without a unit
    [TestCase("14-00-7D-01-02-03=300KB", Work, 0L)]
    [TestCase("14-00-7D-01-02-03=300KB", "", 0L)]
    [TestCase("00-AA-BB-CC-DD-EE=0; *=300KB", Work, 0L)] // the listed network has no limit
    [TestCase("00-AA-BB-CC-DD-EE=0; *=300KB", Home, 300L * 1024)]
    [TestCase("*=300KB; 00-AA-BB-CC-DD-EE=0", Work, 0L)] // the order does not matter
    [TestCase("00-AA-BB-CC-DD-EE=0; *=300KB", "", 300L * 1024)] // a network that is not known is another network
    [TestCase("00-AA-BB-CC-DD-EE=2MB; 14-00-7D-01-02-03=1MB; *=1KB", Work + "," + Home, 1024L * 1024)] // the lowest of two
    [TestCase("00-AA-BB-CC-DD-EE=2MB; *=1KB", Work + "," + Home, 2048L * 1024)]
    public void TheLimitIsTheOneOfTheNetwork(string networks, string gateways, long expected)
        => Assert.That(ThrottleNetworks.Parse(networks, "x")!.LimitFor(gateways.Split(',', StringSplitOptions.RemoveEmptyEntries)), Is.EqualTo(expected));

    [Test]
    [Category("Targeted")]
    [TestCase("14-00-7D-01-02-03")]
    [TestCase("192.168.1.1=1MB")]
    [TestCase("14-00-7D-01-02=1MB")]
    [TestCase("14-00-7D-01-02-0G=1MB")]
    [TestCase("14-00-7D-01-02-03=fast")]
    [TestCase("14-00-7D-01-02-03=1MB; 14:00:7d:01:02:03=2MB")]
    [TestCase("*=1MB; *=2MB")]
    public void ANetworkThatCannotBeReadIsReported(string networks)
        => Assert.That(() => ThrottleNetworks.Parse(networks, "throttle-upload-networks"), Throws.InstanceOf<UserInformationException>()
            .With.Message.Contains("throttle-upload-networks"));

    [Test]
    [Category("Targeted")]
    public void AnEmptyListIsNone()
    {
        Assert.That(ThrottleNetworks.Parse(null, "x"), Is.Null);
        Assert.That(ThrottleNetworks.Parse(" ", "x"), Is.Null);
        Assert.That(ThrottleNetworks.Parse(";", "x"), Is.Null);
    }

    [Test]
    [Category("Targeted")]
    public void TheGatewayIsFoundInTheArpTableOfLinux()
    {
        string[] lines =
        [
            "IP address       HW type     Flags       HW address            Mask     Device",
            "192.168.1.10     0x1         0x2         00:aa:bb:cc:dd:ee     *        eth0",
            "192.168.1.1      0x1         0x2         14:00:7d:01:02:03     *        eth0",
            "192.168.1.2      0x1         0x0         00:00:00:00:00:00     *        eth0",
        ];

        Assert.Multiple(() =>
        {
            Assert.That(NetworkGateways.FromProcNetArp(lines, IPAddress.Parse("192.168.1.1")), Is.EqualTo(Home));
            Assert.That(NetworkGateways.FromProcNetArp(lines, IPAddress.Parse("192.168.1.2")), Is.Null, "an entry without an answer");
            Assert.That(NetworkGateways.FromProcNetArp(lines, IPAddress.Parse("192.168.1.3")), Is.Null);
        });
    }

    [Test]
    [Category("Targeted")]
    public void TheGatewayIsFoundInTheOutputOfArpOnMacOS()
    {
        var address = IPAddress.Parse("192.168.1.1");
        Assert.Multiple(() =>
        {
            Assert.That(NetworkGateways.FromArpCommand("? (192.168.1.1) at 14:0:7d:1:2:3 on en0 ifscope [ethernet]\n", address), Is.EqualTo(Home));
            Assert.That(NetworkGateways.FromArpCommand("? (192.168.1.1) at (incomplete) on en0 ifscope [ethernet]\n", address), Is.Null);
            Assert.That(NetworkGateways.FromArpCommand("192.168.1.1 (192.168.1.1) -- no entry\n", address), Is.Null);
        });
    }

    [Test]
    [Category("Targeted")]
    public void TheGatewaysOfThisComputerCanBeRead()
    {
        // A build machine may have no gateway, so only the form is checked
        var gateways = NetworkGateways.GetHardwareAddresses();
        TestContext.Progress.WriteLine($"Found {gateways.Length} gateway(s)");
        foreach (var gateway in gateways)
            Assert.That(gateway, Does.Match("^[0-9A-F]{12}$"));
    }

    /// <summary>
    /// Collects the messages that tell which limit the network set
    /// </summary>
    private sealed class ThrottleLog : ILogDestination
    {
        public readonly ConcurrentQueue<string> Applied = new();

        public void WriteMessage(LogEntry entry)
        {
            if (entry.Id?.EndsWith("ThrottleNetworkApplied") == true)
                Applied.Enqueue(entry.FormattedMessage);
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task TheLimitChangesWithTheNetworkWhileABackupRunsAsync()
    {
        var data = new byte[600 * 1024];
        new Random(1).NextBytes(data);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "a.bin"), data);

        var options = new Dictionary<string, string?>(TestOptions)
        {
            ["throttle-upload-networks"] = "00-AA-BB-CC-DD-EE=0; *=100KB",
            ["no-encryption"] = "true",
        };

        var readGateways = Controller.ReadNetworkGateways;
        var interval = Controller.ThrottleScheduleCheckInterval;
        var reads = 0;
        // The computer moves from home to work at the third check, two seconds into the backup
        Controller.ReadNetworkGateways = () => Interlocked.Increment(ref reads) < 3 ? [Home] : [Work];
        Controller.ThrottleScheduleCheckInterval = TimeSpan.FromSeconds(1);
        try
        {
            var log = new ThrottleLog();
            var watch = Stopwatch.StartNew();
            using (Log.StartScope(log, LogMessageType.Information))
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
            watch.Stop();

            TestContext.Progress.WriteLine($"Backup took {watch.Elapsed}: {string.Join(" | ", log.Applied)}");
            Assert.Multiple(() =>
            {
                Assert.That(log.Applied, Has.Count.EqualTo(2), "one message for each network");
                Assert.That(log.Applied, Has.Some.Contains("14-00-7D-01-02-03").And.Contains(Library.Utility.Utility.FormatSizeString(100 * 1024) + "/s"));
                Assert.That(log.Applied, Has.Some.Contains("00-AA-BB-CC-DD-EE").And.Contains("unlimited"));
                // 600 KB of random data takes about six seconds at 100 KB/s
                Assert.That(watch.Elapsed, Is.GreaterThan(TimeSpan.FromSeconds(1.5)), "the upload was not slowed down at home");
            });
        }
        finally
        {
            Controller.ReadNetworkGateways = readGateways;
            Controller.ThrottleScheduleCheckInterval = interval;
        }
    }

    /// <summary>
    /// The checks of the network run on a timer, so a slow check can end after the next one. The network it
    /// read is then older than the one in use, and must not replace it, even for a moment.
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task ASlowCheckDoesNotBringBackTheNetworkBeforeAsync()
    {
        var data = new byte[600 * 1024];
        new Random(1).NextBytes(data);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "a.bin"), data);

        // Both networks have a limit, so the backup still runs when the slow check ends
        var options = new Dictionary<string, string?>(TestOptions)
        {
            ["throttle-upload-networks"] = "00-AA-BB-CC-DD-EE=60KB; *=100KB",
            ["no-encryption"] = "true",
        };

        var readGateways = Controller.ReadNetworkGateways;
        var interval = Controller.ThrottleScheduleCheckInterval;
        var reads = 0;
        // The first timer check still sees home, but only returns after the next check has seen work
        Controller.ReadNetworkGateways = () =>
        {
            var read = Interlocked.Increment(ref reads);
            if (read == 2)
            {
                Thread.Sleep(TimeSpan.FromSeconds(1.5));
                return [Home];
            }
            return read < 2 ? [Home] : [Work];
        };
        Controller.ThrottleScheduleCheckInterval = TimeSpan.FromSeconds(1);
        try
        {
            var log = new ThrottleLog();
            using (Log.StartScope(log, LogMessageType.Information))
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

            TestContext.Progress.WriteLine(string.Join(" | ", log.Applied));
            Assert.That(log.Applied, Has.Count.EqualTo(2), "home, then work, and not home again");
            Assert.That(log.Applied.Last(), Does.Contain("00-AA-BB-CC-DD-EE"));
        }
        finally
        {
            Controller.ReadNetworkGateways = readGateways;
            Controller.ThrottleScheduleCheckInterval = interval;
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task ANetworkThatCannotBeReadStopsTheOperationAsync()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");
        var options = new Dictionary<string, string?>(TestOptions) { ["throttle-download-networks"] = "home=1MB" };

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        Assert.That(async () => await c.BackupAsync([DATAFOLDER]), Throws.InstanceOf<UserInformationException>()
            .With.Message.Contains("throttle-download-networks"));
    }
}
