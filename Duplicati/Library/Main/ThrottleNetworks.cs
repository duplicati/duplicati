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
using Duplicati.Library.Interface;

namespace Duplicati.Library.Main
{
    /// <summary>
    /// Speed limits for networks, such as a lower upload limit at home than at work (#866).
    /// The limits are a list separated by <c>;</c>, each written as <c>address=size</c>, where the
    /// address is the hardware (MAC) address of the gateway of the network, or <c>*</c> for any network
    /// that is not listed, for example <c>14-00-7D-01-02-03=0; *=300KB</c>. The size 0 is no limit.
    /// </summary>
    internal sealed class ThrottleNetworks
    {
        /// <summary>
        /// The limits in bytes per second for the listed networks, by the address of the gateway
        /// </summary>
        private readonly Dictionary<string, long> m_limits;

        /// <summary>
        /// The limit in bytes per second for networks that are not listed, or 0 for none
        /// </summary>
        private readonly long m_otherLimit;

        private ThrottleNetworks(Dictionary<string, long> limits, long otherLimit)
        {
            m_limits = limits;
            m_otherLimit = otherLimit;
        }

        /// <summary>
        /// Reads the limits
        /// </summary>
        /// <param name="value">The limits, as written in the option</param>
        /// <param name="optionName">The name of the option, for the error message</param>
        /// <returns>The limits, or null if the value is empty</returns>
        /// <exception cref="UserInformationException">The value cannot be read</exception>
        public static ThrottleNetworks? Parse(string? value, string optionName)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            var limits = new Dictionary<string, long>(StringComparer.Ordinal);
            long? otherLimit = null;
            foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var (network, limit) = ParseEntry(part);
                    if (network == null ? otherLimit.HasValue : limits.ContainsKey(network))
                        throw new FormatException("The network is listed more than once");

                    if (network == null)
                        otherLimit = limit;
                    else
                        limits[network] = limit;
                }
                catch (Exception ex) when (ex is not UserInformationException and not OperationCanceledException)
                {
                    throw new UserInformationException(Strings.Controller.InvalidThrottleNetwork(optionName, part, ex.Message), "InvalidThrottleNetwork", ex);
                }
            }

            return limits.Count == 0 && otherLimit == null ? null : new ThrottleNetworks(limits, otherLimit ?? 0);
        }

        /// <summary>
        /// Reads one limit, such as <c>14-00-7D-01-02-03=300KB</c>
        /// </summary>
        /// <param name="text">The text</param>
        /// <returns>The address of the gateway, or null for any other network, and the limit</returns>
        private static (string? Network, long Limit) ParseEntry(string text)
        {
            var eq = text.LastIndexOf('=');
            if (eq < 0)
                throw new FormatException("A network is written as \"address=size\"");

            var name = text[..eq].Trim();
            var network = name == "*" ? null : NetworkGateways.Normalize(name)
                ?? throw new FormatException("The address is written as six pairs of hexadecimal digits, such as 14-00-7D-01-02-03, or as *");

            var limit = Library.Utility.Sizeparser.ParseSize(text[(eq + 1)..].Trim(), "kb");
            if (limit < 0)
                throw new FormatException("The size cannot be negative");

            return (network, limit);
        }

        /// <summary>
        /// Finds the limit for the networks the computer is connected to
        /// </summary>
        /// <param name="gateways">The addresses of the gateways, as <see cref="NetworkGateways.GetHardwareAddresses"/> returns them</param>
        /// <returns>The lowest limit of the networks that are listed, the limit of other networks if none is, or 0 for no limit</returns>
        public long LimitFor(IEnumerable<string> gateways)
        {
            var found = false;
            var limit = 0L;
            foreach (var gateway in gateways)
                if (m_limits.TryGetValue(gateway, out var networkLimit))
                {
                    found = true;
                    limit = ThrottleSchedule.Combine(limit, networkLimit);
                }

            return found ? limit : m_otherLimit;
        }
    }
}
