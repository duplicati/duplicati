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
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Server;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The server can send its log to syslog, issue #1417
/// </summary>
[TestFixture]
public class SyslogLogDestinationTests
{
    private static LogEntry Entry(LogMessageType level, string message, Exception? exception = null)
        => new(message, [], level, "Duplicati.Library.Main.Controller", "CompletedOperation", exception!)
        {
            When = new DateTime(2026, 12, 3, 9, 8, 7, 123, DateTimeKind.Utc).AddTicks(4560)
        };

    [Test]
    public void AMessageToASyslogServerIsRfc5424()
    {
        var text = SyslogLogDestination.FormatRfc5424(3, Entry(LogMessageType.Warning, "The operation Backup has completed"), "backup-host", 4242);

        Assert.That(text, Is.EqualTo("<28>1 2026-12-03T09:08:07.123456Z backup-host duplicati 4242 CompletedOperation - [Warning-Duplicati.Library.Main.Controller-CompletedOperation]: The operation Backup has completed"));
    }

    [Test]
    public void AMessageToTheLocalSyslogIsRfc3164()
    {
        var entry = Entry(LogMessageType.Error, "Failed");
        var local = entry.When.ToLocalTime();
        var month = CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(local.Month);

        var text = SyslogLogDestination.FormatRfc3164(16, entry, 4242);

        Assert.That(text, Is.EqualTo($"<131>{month} {local.Day,2} {local:HH:mm:ss} duplicati[4242]: [Error-Duplicati.Library.Main.Controller-CompletedOperation]: Failed"));
    }

    [Test]
    public void AMessageStaysOnOneLineAndNamesTheError()
    {
        var text = SyslogLogDestination.MessageText(Entry(LogMessageType.Error, "First line\r\nsecond line\nthird", new IOException("Disk full")));

        Assert.That(text, Is.EqualTo("[Error-Duplicati.Library.Main.Controller-CompletedOperation]: First line second line third (IOException: Disk full)"));
    }

    [Test]
    [TestCase(LogMessageType.Error, 3)]
    [TestCase(LogMessageType.Warning, 4)]
    [TestCase(LogMessageType.Retry, 4)]
    [TestCase(LogMessageType.Information, 6)]
    [TestCase(LogMessageType.DryRun, 6)]
    [TestCase(LogMessageType.Verbose, 7)]
    [TestCase(LogMessageType.Profiling, 7)]
    public void LevelsBecomeSyslogSeverities(LogMessageType level, int severity)
        => Assert.That(SyslogLogDestination.ToSeverity(level), Is.EqualTo(severity));

    [Test]
    [TestCase(null, 3)]
    [TestCase("daemon", 3)]
    [TestCase("user", 1)]
    [TestCase("LOCAL0", 16)]
    [TestCase("local7", 23)]
    public void FacilitiesAreKnownByName(string? name, int code)
        => Assert.That(SyslogLogDestination.ParseFacility(name), Is.EqualTo(code));

    [Test]
    [TestCase("nope")]
    [TestCase("")]
    public void AnUnknownTargetOrFacilityIsNotUsed(string facilityOrEmpty)
    {
        var options = new Dictionary<string, string?>
        {
            [Program.SYSLOG_OPTION] = facilityOrEmpty == "" ? "http://127.0.0.1:514" : "udp://127.0.0.1",
            [Program.SYSLOG_FACILITY_OPTION] = facilityOrEmpty
        };

        Assert.That(Program.CreateSyslogDestination(options), Is.Null);
    }

    [Test]
    [Platform("Win")]
    public void TheLocalSyslogIsNotUsedOnWindows()
        => Assert.That(Program.CreateSyslogDestination(new() { [Program.SYSLOG_OPTION] = "local" }), Is.Null);

    [Test]
    public void WithoutTheOptionNothingIsSent()
        => Assert.That(Program.CreateSyslogDestination(new()), Is.Null);

    [Test]
    public async Task TheOptionsSendTheLogToASyslogServerOverUdp()
    {
        using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
        var syslog = Program.CreateSyslogDestination(new()
        {
            [Program.SYSLOG_OPTION] = $"udp://127.0.0.1:{port}",
            [Program.SYSLOG_LEVEL_OPTION] = "Warning",
            [Program.SYSLOG_FACILITY_OPTION] = "local0",
        });

        Assert.That(syslog, Is.Not.Null);
        Assert.That(syslog!.Value.Level, Is.EqualTo(LogMessageType.Warning));
        using (syslog.Value.Destination)
            syslog.Value.Destination.WriteMessage(Entry(LogMessageType.Warning, "Sent over UDP"));

        var received = await server.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var text = Encoding.UTF8.GetString(received.Buffer);
        Assert.That(text, Does.StartWith("<132>1 2026-12-03T09:08:07.123456Z "));
        Assert.That(text, Does.EndWith(" duplicati " + Environment.ProcessId + " CompletedOperation - [Warning-Duplicati.Library.Main.Controller-CompletedOperation]: Sent over UDP"));
    }

    [Test]
    public async Task TheOptionsSendTheLogToASyslogServerOverTcp()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var syslog = Program.CreateSyslogDestination(new() { [Program.SYSLOG_OPTION] = $"tcp://127.0.0.1:{port}" });
            Assert.That(syslog, Is.Not.Null);
            Assert.That(syslog!.Value.Level, Is.EqualTo(LogMessageType.Information));

            var accept = listener.AcceptTcpClientAsync();
            using (syslog.Value.Destination)
            {
                syslog.Value.Destination.WriteMessage(Entry(LogMessageType.Information, "first"));
                syslog.Value.Destination.WriteMessage(Entry(LogMessageType.Information, "second"));
            }

            using var client = await accept.WaitAsync(TimeSpan.FromSeconds(10));
            using var reader = new StreamReader(client.GetStream(), Encoding.UTF8);
            var all = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));

            // Octet counting: each message is preceded by its length in bytes and a space
            var messages = new List<string>();
            var rest = all;
            while (rest.Length > 0)
            {
                var space = rest.IndexOf(' ');
                var length = int.Parse(rest[..space], CultureInfo.InvariantCulture);
                messages.Add(rest.Substring(space + 1, length));
                rest = rest[(space + 1 + length)..];
            }

            Assert.That(messages, Has.Count.EqualTo(2), all);
            Assert.That(messages[0], Does.StartWith("<30>1 ").And.EndWith("]: first"));
            Assert.That(messages[1], Does.StartWith("<30>1 ").And.EndWith("]: second"));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public void AServerThatIsNotThereDoesNotFailTheLogging()
    {
        // Find a port that nothing listens on
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        using var destination = SyslogLogDestination.Create($"tcp://127.0.0.1:{port}", null);

        Assert.DoesNotThrow(() => destination.WriteMessage(Entry(LogMessageType.Error, "Nobody listens")));
        Assert.DoesNotThrow(() => destination.WriteMessage(Entry(LogMessageType.Error, "Still nobody")));
    }
}
