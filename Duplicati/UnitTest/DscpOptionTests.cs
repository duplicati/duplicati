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
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility.Options;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// The --dscp option marks the packets to a destination, so a router can give the backup
/// another priority than the rest of the traffic (issue #4734). The mark is only in the
/// packets, so the tests that read it look at the packet that opened the connection.
/// </summary>
[TestFixture]
[Category("Targeted")]
public class DscpOptionTests
{
    [TestCase("le", 1)]
    [TestCase("LE", 1)]
    [TestCase("cs0", 0)]
    [TestCase("cs1", 8)]
    [TestCase("af11", 10)]
    [TestCase("af43", 38)]
    [TestCase("ef", 46)]
    [TestCase("cs7", 56)]
    [TestCase("0", 0)]
    [TestCase(" 8 ", 8)]
    [TestCase("63", 63)]
    public void ANameOrANumberIsAccepted(string value, int expected)
    {
        var parsed = DscpOptionsHelper.Parse(new Dictionary<string, string?> { ["dscp"] = value }, null);

        Assert.That(parsed.IsSet, Is.True);
        Assert.That(parsed.Value, Is.EqualTo(expected));
    }

    [TestCase("64")]
    [TestCase("-1")]
    [TestCase("0x08")]
    [TestCase("1.5")]
    [TestCase("low")]
    public void AnotherValueIsReportedToTheUser(string value)
    {
        var ex = Assert.Throws<UserInformationException>(() => DscpOptionsHelper.Parse(new Dictionary<string, string?> { ["dscp"] = value }, null));

        Assert.That(ex!.Message, Does.Contain("--dscp").And.Contain(value));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" ")]
    public void TheTrafficIsNotMarkedWithoutAValue(string? value)
    {
        var options = new Dictionary<string, string?>();
        if (value != null)
            options["dscp"] = value;

        Assert.That(DscpOptionsHelper.Parse(options, null).IsSet, Is.False);
        Assert.That(DscpOptionsHelper.Parse(new Dictionary<string, string?> { ["dscp"] = "le" }, "other-").IsSet, Is.False, "The prefix is part of the name");
        Assert.That(DscpOptionsHelper.Parse(new Dictionary<string, string?> { ["other-dscp"] = "le" }, "other-").Value, Is.EqualTo(1));
    }

    [Test]
    public void TheValueIsSetInTheUpperSixBitsOfTheSocketOption([Values] bool bothAddressFamilies)
    {
        using var marked = bothAddressFamilies
            ? new Socket(SocketType.Stream, ProtocolType.Tcp)
            : new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var plain = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

        new DscpOptionsHelper.DscpOptions(8).ApplyTo(marked);
        new DscpOptionsHelper.DscpOptions(null).ApplyTo(plain);

        if (OperatingSystem.IsMacOS() && marked.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // Darwin only accepts IPV6_TCLASS on an IPv6 TCP socket, even in dual mode.
            var trafficClass = new byte[sizeof(int)];
            marked.GetRawSocketOption(41, 36, trafficClass);
            Assert.That(BitConverter.ToInt32(trafficClass), Is.EqualTo(8 << 2));
        }
        else
            Assert.That(marked.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService), Is.EqualTo(8 << 2));
        Assert.That(plain.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService), Is.EqualTo(0));
    }

    [Test]
    public async Task AResolvedIPv4DestinationUsesAnIPv4SocketForTheMark()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ip = (IPEndPoint)listener.LocalEndpoint;
        EndPoint destination = OperatingSystem.IsMacOS() ? new DnsEndPoint("127.0.0.1", ip.Port) : ip;
        using var socket = await new DscpOptionsHelper.DscpOptions(8).ConnectAsync(destination, cts.Token);
        Assert.That(socket.AddressFamily, Is.EqualTo(AddressFamily.InterNetwork));
        Assert.That(socket.GetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService), Is.EqualTo(8 << 2));
    }

    /// <summary>
    /// Answers one request with "201 Created", and returns the request and the traffic class of the
    /// packet that opened the connection. Linux can hand that packet to the listener; elsewhere the
    /// traffic class is null.
    /// </summary>
    private static async Task<(string Request, int? TrafficClass)> ServeOneRequestAsync(Socket listener, CancellationToken cancellationToken)
    {
        using var connection = await listener.AcceptAsync(cancellationToken);

        int? trafficClass = null;
        if (OperatingSystem.IsLinux())
        {
            // TCP_SAVED_SYN: the IP and TCP headers of the packet that opened the connection
            var syn = new byte[128];
            connection.GetRawSocketOption(6, 28, syn);
            trafficClass = (syn[0] >> 4) == 4
                ? syn[1]
                : ((syn[0] & 0x0F) << 4) | (syn[1] >> 4);
        }

        var buffer = new byte[4096];
        var received = new StringBuilder();
        while (!received.ToString().Contains("\r\n\r\n"))
        {
            var read = await connection.ReceiveAsync(buffer, cancellationToken);
            if (read == 0)
                break;
            received.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        await connection.SendAsync(Encoding.ASCII.GetBytes("HTTP/1.1 201 Created\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), cancellationToken);
        return (received.ToString(), trafficClass);
    }

    [TestCase(null, 0, "127.0.0.1")]
    [TestCase("le", 1, "127.0.0.1")]
    [TestCase("cs1", 8, "127.0.0.1")]
    [TestCase("le", 1, "[::1]")]
    [TestCase("46", 46, "localhost")]
    public async Task AWebDavConnectionIsOpenedWithTheMark(string? dscp, int expected, string host)
    {
        if (host == "[::1]" && !Socket.OSSupportsIPv6)
            Assert.Ignore("The test needs IPv6");

        // Both address families, as "localhost" may be either
        using var listener = Socket.OSSupportsIPv6
            ? new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = true }
            : new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (OperatingSystem.IsLinux())
            // TCP_SAVE_SYN: keep the packet that opens each connection
            listener.SetRawSocketOption(6, 27, BitConverter.GetBytes(1));
        listener.Bind(new IPEndPoint(Socket.OSSupportsIPv6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
        listener.Listen(1);
        var port = ((IPEndPoint)listener.LocalEndPoint!).Port;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = ServeOneRequestAsync(listener, cts.Token);

        var options = new Dictionary<string, string?> { ["auth-username"] = "user", ["auth-password"] = "pass" };
        if (dscp != null)
            options["dscp"] = dscp;

        using (var backend = new WEBDAV($"webdav://{host}:{port}/folder/", options))
            await backend.CreateFolderAsync(cts.Token);

        var (request, trafficClass) = await server;

        Assert.That(request, Does.StartWith("MKCOL /folder/ "), "The request arrives as without the mark");
        Assert.That(request, Does.Contain("Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:pass"))));
        if (trafficClass.HasValue)
            Assert.That(trafficClass.Value >> 2, Is.EqualTo(expected), "The DSCP value of the packet that opened the connection");
    }
}
