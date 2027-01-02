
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

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;

namespace Duplicati.Library.Utility.Options;

/// <summary>
/// Helper class for the option that marks the traffic to a destination with a DSCP value,
/// so routers can give it another priority than the rest of the traffic
/// </summary>
public static class DscpOptionsHelper
{
    /// <summary>
    /// The log tag for this class
    /// </summary>
    private static readonly string LOGTAG = Logging.Log.LogTagFromType(typeof(DscpOptionsHelper));

    /// <summary>
    /// The name of the DSCP option, without a prefix
    /// </summary>
    public const string DscpOption = "dscp";

    /// <summary>
    /// The highest DSCP value; the field has six bits
    /// </summary>
    private const int MaxDscp = 63;

    /// <summary>
    /// The names of the DSCP values that can be given instead of a number
    /// </summary>
    private static readonly IReadOnlyDictionary<string, int> Names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["le"] = 1,
        ["cs0"] = 0, ["cs1"] = 8, ["cs2"] = 16, ["cs3"] = 24, ["cs4"] = 32, ["cs5"] = 40, ["cs6"] = 48, ["cs7"] = 56,
        ["af11"] = 10, ["af12"] = 12, ["af13"] = 14,
        ["af21"] = 18, ["af22"] = 20, ["af23"] = 22,
        ["af31"] = 26, ["af32"] = 28, ["af33"] = 30,
        ["af41"] = 34, ["af42"] = 36, ["af43"] = 38,
        ["ef"] = 46,
    };

    /// <summary>
    /// Gets the DSCP option
    /// </summary>
    /// <param name="prefix">The prefix for the option, or null for none</param>
    /// <returns>The DSCP option</returns>
    public static CommandLineArgument[] GetOptions(string? prefix) =>
    [
        new CommandLineArgument($"{prefix}{DscpOption}", CommandLineArgument.ArgumentType.String, Strings.DscpOptionsHelper.DescriptionShort, Strings.DscpOptionsHelper.DescriptionLong(string.Join(", ", Names.Keys.Select(x => x.ToUpperInvariant()))))
    ];

    /// <summary>
    /// Parses the DSCP option from an options dictionary
    /// </summary>
    /// <param name="options">The options dictionary</param>
    /// <param name="prefix">The prefix for the option, or null for none</param>
    /// <returns>The DSCP configuration</returns>
    public static DscpOptions Parse(IReadOnlyDictionary<string, string?> options, string? prefix)
    {
        var name = $"{prefix}{DscpOption}";
        if (!options.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
            return new DscpOptions(null);

        value = value.Trim();
        if (Names.TryGetValue(value, out var named))
            return new DscpOptions(named);
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number <= MaxDscp)
            return new DscpOptions(number);

        throw new UserInformationException(Strings.DscpOptionsHelper.InvalidValueError(name, value, MaxDscp), "InvalidDscpValue");
    }

    /// <summary>
    /// The DSCP configuration
    /// </summary>
    /// <param name="Value">The DSCP value to mark the traffic with, or null to leave the traffic unmarked</param>
    public sealed record DscpOptions(int? Value)
    {
        /// <summary>
        /// The level of the IPv6 socket options
        /// </summary>
        private const int IPPROTO_IPV6 = 41;

        /// <summary>
        /// Whether the traffic is marked
        /// </summary>
        public bool IsSet => Value.HasValue;

        /// <summary>
        /// Marks the packets that a socket sends with the DSCP value. This is done before the
        /// socket connects, so the packets that open the connection are marked too.
        /// A system that refuses the mark still gets its connection, so this only warns.
        /// </summary>
        /// <param name="socket">The socket to mark</param>
        public void ApplyTo(Socket socket)
        {
            if (TryApplyTo(socket) is { } refusal)
                LogRefusal(refusal);
        }

        /// <summary>
        /// Marks the packets that a socket sends with the DSCP value
        /// </summary>
        /// <param name="socket">The socket to mark</param>
        /// <returns>The error of a system that refuses the mark, or null if the socket is marked</returns>
        private SocketException? TryApplyTo(Socket socket)
        {
            if (!Value.HasValue)
                return null;

            // The DSCP value is the upper six bits of the traffic class; the lower two are for
            // congestion notification, which the system handles for TCP
            var trafficClass = Value.Value << 2;
            SocketException? refusal = null;

            // A socket for both address families sends IPv4 packets with the IPv4 setting
            // and IPv6 packets with the IPv6 setting, so such a socket gets both. Each is set
            // on its own, so a system that refuses one of them still marks the other packets.
            if (socket.AddressFamily == AddressFamily.InterNetwork || (socket.DualMode && !OperatingSystem.IsMacOS()))
            {
                try
                {
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, trafficClass);
                }
                catch (SocketException ex)
                {
                    refusal = ex;
                }
            }

            if (socket.AddressFamily == AddressFamily.InterNetworkV6)
            {
                try
                {
                    // .NET has no name for the traffic class of IPv6, and the number differs per system
                    socket.SetRawSocketOption(IPPROTO_IPV6, OperatingSystem.IsWindows() ? 39 : OperatingSystem.IsMacOS() ? 36 : 67, BitConverter.GetBytes(trafficClass));
                }
                catch (SocketException ex)
                {
                    refusal ??= ex;
                }
            }

            return refusal;
        }

        /// <summary>
        /// Warns that the system refused the mark
        /// </summary>
        /// <param name="refusal">The error of the system</param>
        private void LogRefusal(SocketException refusal)
            => Logging.Log.WriteWarningMessage(LOGTAG, "DscpNotApplied", refusal, "Failed to mark the connection with DSCP {0}: {1}", Value, refusal.Message);

        /// <summary>
        /// Opens a connection that is marked with the DSCP value
        /// </summary>
        /// <param name="endPoint">The host and port to connect to</param>
        /// <param name="refused">Called with the error of a system that refuses the mark</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The connected socket</returns>
        internal async ValueTask<Socket> ConnectAsync(EndPoint endPoint, Action<SocketException> refused, CancellationToken cancellationToken)
        {
            // The host name is resolved here, so each of its addresses gets a socket of its own,
            // in the family of the address. One socket for the host name only reaches the first
            // address on Linux and macOS: after a failed attempt .NET replaces the socket there,
            // which it cannot do for a socket that has these options set. Darwin also rejects
            // IP_TOS on a socket for both address families.
            if (endPoint is DnsEndPoint dns)
                return await ConnectAsync(await Dns.GetHostAddressesAsync(dns.Host, dns.AddressFamily, cancellationToken).ConfigureAwait(false), dns.Port, refused, cancellationToken).ConfigureAwait(false);

            var socket = endPoint is IPEndPoint ip
                ? new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                : new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.NoDelay = true;
                if (TryApplyTo(socket) is { } refusal)
                    refused(refusal);
                await socket.ConnectAsync(endPoint, cancellationToken).ConfigureAwait(false);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Opens a marked connection to the first of the addresses of a host that answers
        /// </summary>
        /// <param name="addresses">The addresses of the host, in the order to try them</param>
        /// <param name="port">The port to connect to</param>
        /// <param name="refused">Called with the error of a system that refuses the mark</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The connected socket</returns>
        internal async ValueTask<Socket> ConnectAsync(IReadOnlyList<IPAddress> addresses, int port, Action<SocketException> refused, CancellationToken cancellationToken)
        {
            for (var i = 0; i < addresses.Count; i++)
            {
                try
                {
                    var address = addresses[i];
                    if (address.IsIPv4MappedToIPv6)
                        address = address.MapToIPv4();
                    return await ConnectAsync(new IPEndPoint(address, port), refused, cancellationToken).ConfigureAwait(false);
                }
                catch (SocketException) when (i + 1 < addresses.Count && !cancellationToken.IsCancellationRequested)
                {
                    // The next address is tried, so the error that is reported is the one of the last address
                }
            }

            throw new SocketException((int)SocketError.HostNotFound);
        }

        /// <summary>
        /// Makes a handler open its connections marked with the DSCP value.
        /// The handler is not changed when the traffic is not marked.
        /// </summary>
        /// <param name="handler">The handler to configure</param>
        /// <returns>The configured handler</returns>
        public SocketsHttpHandler ConfigureHandler(SocketsHttpHandler handler)
        {
            if (IsSet)
            {
                // A system that refuses the mark does so for every connection, and a handler can
                // open many, so the handler warns once
                var warned = 0;
                void WarnOnce(SocketException refusal)
                {
                    if (Interlocked.Exchange(ref warned, 1) == 0)
                        LogRefusal(refusal);
                }

                handler.ConnectCallback = async (context, cancellationToken)
                    => new NetworkStream(await ConnectAsync(context.DnsEndPoint, WarnOnce, cancellationToken).ConfigureAwait(false), ownsSocket: true);
            }

            return handler;
        }
    }
}
