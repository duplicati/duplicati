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
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Tmds.DBus.Protocol;

namespace Duplicati.Server
{
    /// <summary>
    /// Tells whether the internet connection of the computer is metered, as the operating system
    /// reports it, so scheduled backups can wait for a connection that is not (#1705):
    /// a metered connection on Windows, a metered connection in NetworkManager on Linux, and an
    /// expensive connection (cellular, Personal Hotspot) or one in Low Data Mode on macOS.
    /// </summary>
    public static class MeteredConnection
    {
        private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType(typeof(MeteredConnection));

        /// <summary>
        /// How long the operating system gets to answer
        /// </summary>
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Returns whether the connection is metered
        /// </summary>
        /// <returns>True if it is metered, false if not, or null if the operating system does not tell</returns>
        public static bool? IsMetered()
        {
            try
            {
                if (OperatingSystem.IsWindows())
                    return Windows.IsMetered();
                if (OperatingSystem.IsLinux())
                    return Linux.IsMetered();
                if (OperatingSystem.IsMacOS())
                    return MacOS.IsMetered();
            }
            catch (Exception ex)
            {
                Library.Logging.Log.WriteVerboseMessage(LOGTAG, "MeteredCheckFailed", ex, "Failed to find out whether the connection is metered: {0}", ex.Message);
            }

            return null;
        }

        /// <summary>
        /// Reads the connection cost with <c>GetNetworkConnectivityHint</c>
        /// </summary>
        internal static class Windows
        {
            /// <summary>
            /// The cost of the connection, as in <c>NL_NETWORK_CONNECTIVITY_COST_HINT</c>
            /// </summary>
            internal enum CostHint
            {
                Unknown = 0,
                Unrestricted = 1,
                Fixed = 2,
                Variable = 3
            }

            /// <summary>
            /// The <c>NL_NETWORK_CONNECTIVITY_HINT</c> structure
            /// </summary>
            [StructLayout(LayoutKind.Sequential)]
            internal struct ConnectivityHint
            {
                public int ConnectivityLevel;
                public CostHint ConnectivityCost;
                [MarshalAs(UnmanagedType.U1)] public bool ApproachingDataLimit;
                [MarshalAs(UnmanagedType.U1)] public bool OverDataLimit;
                [MarshalAs(UnmanagedType.U1)] public bool Roaming;
            }

            [DllImport("iphlpapi.dll", ExactSpelling = true)]
            private static extern int GetNetworkConnectivityHint(out ConnectivityHint hint);

            /// <summary>
            /// Returns whether the connection is metered
            /// </summary>
            /// <returns>True if it is metered, false if not, or null if Windows does not tell</returns>
            [SupportedOSPlatform("windows")]
            public static bool? IsMetered()
            {
                try
                {
                    return GetNetworkConnectivityHint(out var hint) == 0 ? IsMetered(hint) : null;
                }
                catch (EntryPointNotFoundException)
                {
                    // Windows before version 2004 does not have the function
                    return null;
                }
            }

            /// <summary>
            /// Returns whether a connectivity hint is for a metered connection. A connection with a fixed or
            /// variable cost is metered, as is one that roams or is over its data limit.
            /// </summary>
            /// <param name="hint">The hint</param>
            /// <returns>True if it is metered, false if not, or null if the cost is not known</returns>
            internal static bool? IsMetered(ConnectivityHint hint)
            {
                if (hint.Roaming || hint.OverDataLimit)
                    return true;

                return hint.ConnectivityCost switch
                {
                    CostHint.Fixed or CostHint.Variable => true,
                    CostHint.Unrestricted => false,
                    _ => null
                };
            }
        }

        /// <summary>
        /// Reads the <c>Metered</c> property of NetworkManager on the system bus
        /// </summary>
        internal static class Linux
        {
            /// <summary>
            /// Returns whether the connection is metered
            /// </summary>
            /// <returns>True if it is metered, false if not, or null if NetworkManager does not tell or is not running</returns>
            [SupportedOSPlatform("linux")]
            public static bool? IsMetered()
            {
                var connection = DBusConnection.System;
                var call = connection.CallMethodAsync(
                    CreateGetMessage(),
                    (Message m, object? _) => m.GetBodyReader().ReadVariantValue().GetUInt32(),
                    null);

                if (!call.Wait(Timeout))
                {
                    call.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    return null;
                }

                return FromNetworkManager(call.Result);

                MessageBuffer CreateGetMessage()
                {
                    var writer = connection.GetMessageWriter();
                    writer.WriteMethodCallHeader(
                        destination: "org.freedesktop.NetworkManager",
                        path: "/org/freedesktop/NetworkManager",
                        @interface: "org.freedesktop.DBus.Properties",
                        signature: "ss",
                        member: "Get");
                    writer.WriteString("org.freedesktop.NetworkManager");
                    writer.WriteString("Metered");
                    return writer.CreateMessage();
                }
            }

            /// <summary>
            /// Maps an <c>NMMetered</c> value; NetworkManager advises treating a guessed yes as yes
            /// </summary>
            /// <param name="value">The value: 0 unknown, 1 yes, 2 no, 3 guessed yes, 4 guessed no</param>
            /// <returns>True if it is metered, false if not, or null if it is not known</returns>
            internal static bool? FromNetworkManager(uint value)
                => value switch
                {
                    1 or 3 => true,
                    2 or 4 => false,
                    _ => null
                };
        }

        /// <summary>
        /// Follows the current path with an <c>nw_path_monitor</c> of the Network framework
        /// </summary>
        [SupportedOSPlatform("macos")]
        internal static class MacOS
        {
            private const string NetworkFramework = "/System/Library/Frameworks/Network.framework/Network";
            private const string LibSystem = "/usr/lib/libSystem.dylib";

            /// <summary>
            /// A block with no captured variables, laid out as the block ABI describes it
            /// </summary>
            [StructLayout(LayoutKind.Sequential)]
            private struct BlockLiteral
            {
                public IntPtr Isa;
                public int Flags;
                public int Reserved;
                public IntPtr Invoke;
                public IntPtr Descriptor;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct BlockDescriptor
            {
                public ulong Reserved;
                public ulong Size;
            }

            /// <summary>
            /// The flag of a block that lives for the whole process
            /// </summary>
            private const int BLOCK_IS_GLOBAL = 1 << 28;

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate void UpdateHandler(IntPtr block, IntPtr path);

            [DllImport(NetworkFramework)]
            private static extern IntPtr nw_path_monitor_create();

            [DllImport(NetworkFramework)]
            private static extern void nw_path_monitor_set_queue(IntPtr monitor, IntPtr queue);

            [DllImport(NetworkFramework)]
            private static extern void nw_path_monitor_set_update_handler(IntPtr monitor, IntPtr handler);

            [DllImport(NetworkFramework)]
            private static extern void nw_path_monitor_start(IntPtr monitor);

            [DllImport(NetworkFramework)]
            [return: MarshalAs(UnmanagedType.U1)]
            private static extern bool nw_path_is_expensive(IntPtr path);

            [DllImport(NetworkFramework)]
            [return: MarshalAs(UnmanagedType.U1)]
            private static extern bool nw_path_is_constrained(IntPtr path);

            [DllImport(LibSystem)]
            private static extern IntPtr dispatch_queue_create(string label, IntPtr attributes);

            private static readonly object Lock = new();

            /// <summary>
            /// The handler, kept so the function pointer the block holds stays valid
            /// </summary>
            private static UpdateHandler? _handler;

            private static readonly ManualResetEventSlim FirstUpdate = new(false);
            private static volatile bool _started;
            private static volatile bool _metered;

            /// <summary>
            /// Returns whether the current path is expensive or constrained
            /// </summary>
            /// <returns>True if it is, false if not, or null if the monitor has not reported a path</returns>
            public static bool? IsMetered()
            {
                Start();
                return FirstUpdate.Wait(Timeout) ? _metered : null;
            }

            /// <summary>
            /// Starts the monitor once; it runs for the life of the process and keeps the last path
            /// </summary>
            private static void Start()
            {
                lock (Lock)
                {
                    if (_started)
                        return;

                    _handler = OnUpdate;
                    var descriptor = Marshal.AllocHGlobal(Marshal.SizeOf<BlockDescriptor>());
                    Marshal.StructureToPtr(new BlockDescriptor { Reserved = 0, Size = (ulong)Marshal.SizeOf<BlockLiteral>() }, descriptor, false);

                    var system = NativeLibrary.Load(LibSystem);
                    var block = Marshal.AllocHGlobal(Marshal.SizeOf<BlockLiteral>());
                    Marshal.StructureToPtr(new BlockLiteral
                    {
                        Isa = NativeLibrary.GetExport(system, "_NSConcreteGlobalBlock"),
                        Flags = BLOCK_IS_GLOBAL,
                        Reserved = 0,
                        Invoke = Marshal.GetFunctionPointerForDelegate(_handler),
                        Descriptor = descriptor
                    }, block, false);

                    var monitor = nw_path_monitor_create();
                    nw_path_monitor_set_queue(monitor, dispatch_queue_create("com.duplicati.metered", IntPtr.Zero));
                    nw_path_monitor_set_update_handler(monitor, block);
                    nw_path_monitor_start(monitor);
                    _started = true;
                }
            }

            /// <summary>
            /// Called on the queue of the monitor with each new path
            /// </summary>
            private static void OnUpdate(IntPtr block, IntPtr path)
            {
                _metered = nw_path_is_expensive(path) || nw_path_is_constrained(path);
                FirstUpdate.Set();
            }
        }
    }
}
