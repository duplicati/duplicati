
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
            if (!Value.HasValue)
                return;

            // The DSCP value is the upper six bits of the traffic class; the lower two are for
            // congestion notification, which the system handles for TCP
            var trafficClass = Value.Value << 2;

            try
            {
                // A socket for both address families sends IPv4 packets with the IPv4 setting
                // and IPv6 packets with the IPv6 setting, so such a socket gets both
                if (socket.AddressFamily == AddressFamily.InterNetwork || (socket.DualMode && !OperatingSystem.IsMacOS()))
                    socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.TypeOfService, trafficClass);

                if (socket.AddressFamily == AddressFamily.InterNetworkV6)
                    // .NET has no name for the traffic class of IPv6, and the number differs per system
                    socket.SetRawSocketOption(IPPROTO_IPV6, OperatingSystem.IsWindows() ? 39 : OperatingSystem.IsMacOS() ? 36 : 67, BitConverter.GetBytes(trafficClass));
            }
            catch (SocketException ex)
            {
                Logging.Log.WriteWarningMessage(LOGTAG, "DscpNotApplied", ex, "Failed to mark the connection with DSCP {0}: {1}", Value.Value, ex.Message);
            }
        }

        /// <summary>
        /// Opens a connection that is marked with the DSCP value
        /// </summary>
        /// <param name="endPoint">The host and port to connect to</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The connected socket</returns>
        internal async ValueTask<Socket> ConnectAsync(EndPoint endPoint, CancellationToken cancellationToken)
        {
            // Darwin rejects IP_TOS on IPv6 TCP sockets, including dual-mode sockets.
            // Resolve first so IPv4 connections get a native IPv4 socket before the SYN.
            if (OperatingSystem.IsMacOS() && endPoint is DnsEndPoint dns)
            {
                var addresses = await Dns.GetHostAddressesAsync(dns.Host, dns.AddressFamily, cancellationToken).ConfigureAwait(false);
                for (var i = 0; i < addresses.Length; i++)
                {
                    try
                    {
                        var address = addresses[i];
                        if (address.IsIPv4MappedToIPv6)
                            address = address.MapToIPv4();
                        return await ConnectAsync(new IPEndPoint(address, dns.Port), cancellationToken).ConfigureAwait(false);
                    }
                    catch (SocketException) when (i + 1 < addresses.Length && !cancellationToken.IsCancellationRequested)
                    {
                        // Try the next address, preserving the last connection error.
                    }
                }

                throw new SocketException((int)SocketError.HostNotFound);
            }

            var socket = endPoint is IPEndPoint ip
                ? new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                : new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                socket.NoDelay = true;
                ApplyTo(socket);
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
        /// Makes a handler open its connections marked with the DSCP value.
        /// The handler is not changed when the traffic is not marked.
        /// </summary>
        /// <param name="handler">The handler to configure</param>
        /// <returns>The configured handler</returns>
        public SocketsHttpHandler ConfigureHandler(SocketsHttpHandler handler)
        {
            if (IsSet)
                handler.ConnectCallback = async (context, cancellationToken)
                    => new NetworkStream(await ConnectAsync(context.DnsEndPoint, cancellationToken).ConfigureAwait(false), ownsSocket: true);

            return handler;
        }
    }
}
