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
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Duplicati.Library.Logging;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Server
{
    /// <summary>
    /// Sends log messages to a syslog server, over UDP or TCP (RFC 5424), or to the local
    /// syslog socket (RFC 3164, as the C library sends them)
    /// </summary>
    public sealed class SyslogLogDestination : ILogDestination, IDisposable
    {
        /// <summary>
        /// The default syslog port
        /// </summary>
        public const int DEFAULT_PORT = 514;

        /// <summary>
        /// The name the messages are sent with
        /// </summary>
        private const string APP_NAME = "duplicati";

        /// <summary>
        /// The longest message sent in one datagram; longer messages are cut
        /// </summary>
        private const int MAX_DATAGRAM_BYTES = 8192;

        /// <summary>
        /// The facility names and their codes
        /// </summary>
        public static readonly string[] FacilityNames =
            ["kern", "user", "mail", "daemon", "auth", "syslog", "lpr", "news", "uucp", "cron", "authpriv", "ftp",
             "", "", "", "", "local0", "local1", "local2", "local3", "local4", "local5", "local6", "local7"];

        /// <summary>
        /// The kind of connection
        /// </summary>
        internal enum Transport { Udp, Tcp, Local }

        private readonly Transport m_transport;
        private readonly string m_host;
        private readonly int m_port;
        private readonly string m_socketPath;
        private readonly int m_facility;
        private readonly string m_hostname;
        private readonly int m_processId;
        private readonly object m_lock = new();
        private Socket? m_socket;

        private SyslogLogDestination(Transport transport, string host, int port, string socketPath, int facility)
        {
            m_transport = transport;
            m_host = host;
            m_port = port;
            m_socketPath = socketPath;
            m_facility = facility;
            m_hostname = Environment.MachineName;
            m_processId = Environment.ProcessId;
        }

        /// <summary>
        /// Creates a destination from a target such as udp://host:514, tcp://host or local
        /// </summary>
        /// <param name="target">The target</param>
        /// <param name="facility">The facility name, such as daemon or local0</param>
        /// <returns>The destination</returns>
        public static SyslogLogDestination Create(string target, string? facility)
        {
            var code = ParseFacility(facility);
            target = target.Trim();

            if (string.Equals(target, "local", StringComparison.OrdinalIgnoreCase))
            {
                if (OperatingSystem.IsWindows())
                    throw new ArgumentException(Strings.Program.SyslogLocalNotSupported);

                var path = OperatingSystem.IsMacOS() ? "/var/run/syslog" : "/dev/log";
                return new SyslogLogDestination(Transport.Local, "", 0, path, code);
            }

            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(uri.Host))
                throw new ArgumentException(Strings.Program.SyslogInvalidTarget(target));

            var port = uri.IsDefaultPort || uri.Port <= 0 ? DEFAULT_PORT : uri.Port;
            return uri.Scheme.ToLowerInvariant() switch
            {
                "udp" => new SyslogLogDestination(Transport.Udp, uri.Host, port, "", code),
                "tcp" => new SyslogLogDestination(Transport.Tcp, uri.Host, port, "", code),
                _ => throw new ArgumentException(Strings.Program.SyslogInvalidTarget(target))
            };
        }

        /// <summary>
        /// Gets the code of a facility name, where daemon is the default
        /// </summary>
        /// <param name="facility">The facility name</param>
        /// <returns>The facility code</returns>
        internal static int ParseFacility(string? facility)
        {
            if (string.IsNullOrWhiteSpace(facility))
                return 3;

            var index = Array.FindIndex(FacilityNames, x => x.Length > 0 && string.Equals(x, facility.Trim(), StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                throw new ArgumentException(Strings.Program.SyslogInvalidFacility(facility));
            return index;
        }

        /// <summary>
        /// Gets the syslog severity of a log level
        /// </summary>
        /// <param name="level">The log level</param>
        /// <returns>The severity</returns>
        internal static int ToSeverity(LogMessageType level)
            => level switch
            {
                LogMessageType.Error => 3,
                LogMessageType.Warning => 4,
                LogMessageType.Retry => 4,
                LogMessageType.Information => 6,
                LogMessageType.DryRun => 6,
                _ => 7
            };

        /// <summary>
        /// Gets the text of a log entry on one line, without the time that the syslog header holds
        /// </summary>
        /// <param name="entry">The log entry</param>
        /// <returns>The text</returns>
        internal static string MessageText(LogEntry entry)
        {
            var text = $"[{entry.FilterTag}]: {entry.FormattedMessage}";
            if (entry.Exception != null)
                text += $" ({entry.Exception.GetType().Name}: {entry.Exception.Message})";

            // A receiver reads a line break as the start of another message
            return text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        }

        /// <summary>
        /// Formats a message as RFC 5424, for a syslog server
        /// </summary>
        internal static string FormatRfc5424(int facility, LogEntry entry, string hostname, int processId)
        {
            var msgid = string.IsNullOrWhiteSpace(entry.Id) ? "-" : HeaderField(entry.Id, 32);
            var host = string.IsNullOrWhiteSpace(hostname) ? "-" : HeaderField(hostname, 255);
            var time = new DateTimeOffset(entry.When.ToUniversalTime()).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
            return $"<{facility * 8 + ToSeverity(entry.Level)}>1 {time} {host} {APP_NAME} {processId} {msgid} - {MessageText(entry)}";
        }

        /// <summary>
        /// Formats a message as RFC 3164, as the C library sends it to the local syslog socket
        /// </summary>
        internal static string FormatRfc3164(int facility, LogEntry entry, int processId)
        {
            var local = entry.When.ToLocalTime();
            var time = string.Format(CultureInfo.InvariantCulture, "{0} {1,2} {2:HH:mm:ss}",
                CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(local.Month), local.Day, local);
            return $"<{facility * 8 + ToSeverity(entry.Level)}>{time} {APP_NAME}[{processId}]: {MessageText(entry)}";
        }

        /// <summary>
        /// Keeps the printable characters without spaces that a header field allows
        /// </summary>
        private static string HeaderField(string value, int maxLength)
        {
            var sb = new StringBuilder();
            foreach (var c in value)
                if (c > 32 && c < 127 && sb.Length < maxLength)
                    sb.Append(c);
            return sb.Length == 0 ? "-" : sb.ToString();
        }

        /// <inheritdoc />
        public void WriteMessage(LogEntry entry)
        {
            var text = m_transport == Transport.Local
                ? FormatRfc3164(m_facility, entry, m_processId)
                : FormatRfc5424(m_facility, entry, m_hostname, m_processId);
            var bytes = Encoding.UTF8.GetBytes(text);

            lock (m_lock)
            {
                try
                {
                    Send(bytes);
                }
                catch
                {
                    // Logging must not fail the operation; connect again for the next message
                    m_socket?.Dispose();
                    m_socket = null;
                }
            }
        }

        /// <summary>
        /// Sends one message, connecting first if needed
        /// </summary>
        private void Send(byte[] bytes)
        {
            if (m_transport == Transport.Tcp)
            {
                if (m_socket == null)
                {
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                    try { socket.Connect(m_host, m_port); }
                    catch { socket.Dispose(); throw; }
                    m_socket = socket;
                }

                // Octet counting (RFC 6587), so a message may hold any character
                var prefix = Encoding.ASCII.GetBytes(bytes.Length.ToString(CultureInfo.InvariantCulture) + " ");
                m_socket.Send(prefix);
                m_socket.Send(bytes);
                return;
            }

            if (m_socket == null)
            {
                var socket = m_transport == Transport.Local
                    ? new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified)
                    : new Socket(SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    if (m_transport == Transport.Local)
                        socket.Connect(new UnixDomainSocketEndPoint(m_socketPath));
                    else
                        socket.Connect(m_host, m_port);
                }
                catch { socket.Dispose(); throw; }
                m_socket = socket;
            }

            m_socket.Send(bytes, 0, Math.Min(bytes.Length, MAX_DATAGRAM_BYTES), SocketFlags.None);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            lock (m_lock)
            {
                m_socket?.Dispose();
                m_socket = null;
            }
        }
    }
}
