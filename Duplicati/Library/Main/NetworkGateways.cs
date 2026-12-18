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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Duplicati.Library.Main
{
    /// <summary>
    /// Finds the hardware (MAC) addresses of the gateways of the computer, which tell the networks it
    /// is connected to apart (#866). Unlike the name of a Wi-Fi network this also works with a cable.
    /// </summary>
    internal static class NetworkGateways
    {
        private static readonly string LOGTAG = Logging.Log.LogTagFromType(typeof(NetworkGateways));

        /// <summary>
        /// Reads the hardware addresses of the gateways
        /// </summary>
        /// <returns>The addresses as 12 upper case hexadecimal digits, sorted; empty if there are none or they are not known</returns>
        public static string[] GetHardwareAddresses()
        {
            var result = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                foreach (var (address, interfaceIndex) in GetGateways())
                {
                    try
                    {
                        if (ReadHardwareAddress(address, interfaceIndex) is string mac)
                            result.Add(mac);
                    }
                    catch (Exception ex)
                    {
                        Logging.Log.WriteVerboseMessage(LOGTAG, "GatewayLookupFailed", ex, "Failed to find the hardware address of a gateway: {0}", ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                Logging.Log.WriteVerboseMessage(LOGTAG, "GatewayListFailed", ex, "Failed to read the gateways of the computer: {0}", ex.Message);
            }

            return result.ToArray();
        }

        /// <summary>
        /// Lists the gateways of the network interfaces that are up
        /// </summary>
        /// <returns>The address of each gateway and the index of its network interface</returns>
        private static IEnumerable<(IPAddress Address, int InterfaceIndex)> GetGateways()
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                // Linux reports some interfaces that work as unknown
                if (nic.OperationalStatus is not (OperationalStatus.Up or OperationalStatus.Unknown) || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                var properties = nic.GetIPProperties();
                foreach (var address in properties.GatewayAddresses.Select(x => x.Address))
                {
                    if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
                        continue;

                    var index = address.AddressFamily == AddressFamily.InterNetworkV6
                        ? nic.Supports(NetworkInterfaceComponent.IPv6) ? properties.GetIPv6Properties()?.Index : null
                        : nic.Supports(NetworkInterfaceComponent.IPv4) ? properties.GetIPv4Properties()?.Index : null;
                    if (index.HasValue)
                        yield return (address, index.Value);
                }
            }
        }

        /// <summary>
        /// Asks the operating system for the hardware address of a gateway
        /// </summary>
        /// <param name="address">The address of the gateway</param>
        /// <param name="interfaceIndex">The index of the network interface</param>
        /// <returns>The hardware address, or null if it is not known</returns>
        private static string? ReadHardwareAddress(IPAddress address, int interfaceIndex)
        {
            if (OperatingSystem.IsWindows())
                return Windows.ReadHardwareAddress(address, interfaceIndex);
            if (address.AddressFamily != AddressFamily.InterNetwork)
                return null;
            if (OperatingSystem.IsLinux())
                return FromProcNetArp(File.ReadAllLines("/proc/net/arp"), address);
            if (OperatingSystem.IsMacOS())
                return FromArpCommand(RunArp(address), address);
            return null;
        }

        /// <summary>
        /// Normalizes a hardware address
        /// </summary>
        /// <param name="text">Six groups of one or two hexadecimal digits, separated by <c>-</c> or <c>:</c></param>
        /// <returns>The address as 12 upper case hexadecimal digits, or null if it is not a hardware address</returns>
        internal static string? Normalize(string text)
        {
            var groups = text.Trim().Split('-', ':');
            if (groups.Length != 6 || groups.Any(x => x.Length is < 1 or > 2 || !x.All(char.IsAsciiHexDigit)))
                return null;

            // macOS leaves out leading zeros
            var mac = string.Concat(groups.Select(x => x.PadLeft(2, '0'))).ToUpperInvariant();
            return mac == "000000000000" ? null : mac;
        }

        /// <summary>
        /// Writes a normalized address the usual way
        /// </summary>
        /// <param name="mac">The address as 12 hexadecimal digits</param>
        /// <returns>The address as six groups separated by <c>-</c></returns>
        internal static string Format(string mac)
            => string.Join("-", mac.Chunk(2).Select(x => new string(x)));

        /// <summary>
        /// Finds an address in <c>/proc/net/arp</c>, whose columns are the IP address, the hardware
        /// type, the flags, the hardware address, the mask and the device
        /// </summary>
        /// <param name="lines">The lines of the file</param>
        /// <param name="address">The address to find</param>
        /// <returns>The hardware address, or null if it is not there</returns>
        internal static string? FromProcNetArp(IEnumerable<string> lines, IPAddress address)
            => lines
                .Select(x => x.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Where(x => x.Length >= 4 && x[0] == address.ToString())
                .Select(x => Normalize(x[3]))
                .FirstOrDefault(x => x != null);

        /// <summary>
        /// Finds an address in the output of <c>arp -n</c> on macOS, such as
        /// <c>? (192.168.1.1) at 14:0:7d:1:2:3 on en0 ifscope [ethernet]</c>
        /// </summary>
        /// <param name="output">The output</param>
        /// <param name="address">The address to find</param>
        /// <returns>The hardware address, or null if it is not there</returns>
        internal static string? FromArpCommand(string output, IPAddress address)
        {
            foreach (var line in output.Split('\n'))
            {
                var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length >= 4 && words[1] == $"({address})" && words[2] == "at" && Normalize(words[3]) is string mac)
                    return mac;
            }

            return null;
        }

        /// <summary>
        /// Runs <c>arp -n</c> for an address
        /// </summary>
        /// <param name="address">The address</param>
        /// <returns>The output of the command</returns>
        [SupportedOSPlatform("macos")]
        private static string RunArp(IPAddress address)
        {
            using var process = Process.Start(new ProcessStartInfo("/usr/sbin/arp", ["-n", address.ToString()])
            {
                RedirectStandardOutput = true,
                UseShellExecute = false
            }) ?? throw new InvalidOperationException("The arp command did not start");

            var output = process.StandardOutput.ReadToEndAsync();
            if (process.WaitForExit(5000) && output.Wait(1000))
                return output.Result;

            process.Kill();
            throw new TimeoutException("The arp command did not finish in time");
        }

        /// <summary>
        /// Reads the neighbor table of Windows
        /// </summary>
        [SupportedOSPlatform("windows")]
        private static class Windows
        {
            // The offsets in MIB_IPNET_ROW2
            private const int RowSize = 88;
            private const int InterfaceIndexOffset = 28;
            private const int PhysicalAddressOffset = 40;
            private const int PhysicalAddressLengthOffset = 72;
            private const int StateOffset = 76;

            /// <summary>
            /// The state of a neighbor that does not answer, <c>NlnsUnreachable</c>
            /// </summary>
            private const int StateUnreachable = 0;

            [DllImport("iphlpapi.dll", ExactSpelling = true)]
            private static extern int GetIpNetEntry2([In, Out] byte[] row);

            [DllImport("iphlpapi.dll", ExactSpelling = true)]
            private static extern int ResolveIpNetEntry2([In, Out] byte[] row, IntPtr sourceAddress);

            /// <summary>
            /// Reads the hardware address of a neighbor, and asks the network for it if Windows does not have it
            /// </summary>
            /// <param name="address">The address of the neighbor</param>
            /// <param name="interfaceIndex">The index of the network interface</param>
            /// <returns>The hardware address, or null if it is not known</returns>
            public static string? ReadHardwareAddress(IPAddress address, int interfaceIndex)
            {
                var row = CreateRow(address, interfaceIndex);
                if (GetIpNetEntry2(row) == 0 && FromRow(row) is string known)
                    return known;

                row = CreateRow(address, interfaceIndex);
                return ResolveIpNetEntry2(row, IntPtr.Zero) == 0 ? FromRow(row) : null;
            }

            /// <summary>
            /// Creates a row with the address to look for
            /// </summary>
            /// <param name="address">The address</param>
            /// <param name="interfaceIndex">The index of the network interface</param>
            /// <returns>The row</returns>
            private static byte[] CreateRow(IPAddress address, int interfaceIndex)
            {
                var row = new byte[RowSize];
                if (address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    // SOCKADDR_IN6: family, port, flow information, address, scope
                    BinaryPrimitives.WriteUInt16LittleEndian(row, 23);
                    address.GetAddressBytes().CopyTo(row, 8);
                    BinaryPrimitives.WriteUInt32LittleEndian(row.AsSpan(24), (uint)address.ScopeId);
                }
                else
                {
                    // SOCKADDR_IN: family, port, address
                    BinaryPrimitives.WriteUInt16LittleEndian(row, 2);
                    address.GetAddressBytes().CopyTo(row, 4);
                }

                BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(InterfaceIndexOffset), interfaceIndex);
                return row;
            }

            /// <summary>
            /// Reads the hardware address from a row
            /// </summary>
            /// <param name="row">The row</param>
            /// <returns>The hardware address, or null if the row has none</returns>
            private static string? FromRow(byte[] row)
                => BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(PhysicalAddressLengthOffset)) == 6
                    && BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(StateOffset)) != StateUnreachable
                    ? Normalize(BitConverter.ToString(row, PhysicalAddressOffset, 6))
                    : null;
        }
    }
}
