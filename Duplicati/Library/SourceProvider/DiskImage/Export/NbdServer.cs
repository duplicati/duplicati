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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;

namespace Duplicati.Library.SourceProvider.DiskImage.Export;

/// <summary>
/// A disk that can be exported over NBD.
/// </summary>
public interface IExportDevice
{
    /// <summary>
    /// The size of the disk in bytes.
    /// </summary>
    long Size { get; }

    /// <summary>
    /// Whether clients may only read the disk.
    /// </summary>
    bool ReadOnly { get; }

    /// <summary>
    /// Reads from the disk.
    /// </summary>
    /// <param name="offset">The disk offset in bytes.</param>
    /// <param name="destination">The buffer to fill.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken);

    /// <summary>
    /// Writes to the disk.
    /// </summary>
    /// <param name="offset">The disk offset in bytes.</param>
    /// <param name="data">The data to write.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    /// <summary>
    /// Makes written data durable.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task FlushAsync(CancellationToken cancellationToken);
}

/// <summary>
/// A minimal Network Block Device (NBD) server, which exports one disk with the
/// fixed newstyle handshake and simple replies, as described in
/// https://github.com/NetworkBlockDevice/nbd/blob/master/doc/proto.md.
/// It is what qemu, qemu-img, qemu-nbd and the Linux nbd client need to read
/// and write the disk; structured replies, block status and TLS are not offered.
/// TLS is not supported, so the server should only listen on a trusted network.
/// </summary>
public sealed class NbdServer : IAsyncDisposable
{
    private static readonly string LOGTAG = Log.LogTagFromType<NbdServer>();

    private const ulong InitPasswd = 0x4e42444d41474943; // "NBDMAGIC"
    private const ulong OptionMagic = 0x49484156454F5054; // "IHAVEOPT"
    private const ulong OptionReplyMagic = 0x3e889045565a9;
    private const uint RequestMagic = 0x25609513;
    private const uint SimpleReplyMagic = 0x67446698;

    private const ushort FlagFixedNewstyle = 1;
    private const ushort FlagNoZeroes = 2;
    private const uint ClientFlagFixedNewstyle = 1;
    private const uint ClientFlagNoZeroes = 2;

    private const uint OptExportName = 1;
    private const uint OptAbort = 2;
    private const uint OptList = 3;
    private const uint OptInfo = 6;
    private const uint OptGo = 7;

    private const uint RepAck = 1;
    private const uint RepServer = 2;
    private const uint RepInfo = 3;
    private const uint RepErrUnsupported = 0x80000001;
    private const uint RepErrInvalid = 0x80000003;
    private const uint RepErrUnknown = 0x80000006;

    private const ushort InfoExport = 0;
    private const ushort InfoBlockSize = 3;

    private const ushort TransmitHasFlags = 1;
    private const ushort TransmitReadOnly = 2;
    private const ushort TransmitSendFlush = 4;
    private const ushort TransmitSendFua = 8;

    private const ushort CmdRead = 0;
    private const ushort CmdWrite = 1;
    private const ushort CmdDisconnect = 2;
    private const ushort CmdFlush = 3;
    private const ushort CommandFlagFua = 1;

    private const uint ErrPerm = 1;
    private const uint ErrIo = 5;
    private const uint ErrInvalid = 22;

    /// <summary>
    /// The smallest request size and alignment the server announces.
    /// </summary>
    public const int MinimumBlockSize = 512;

    /// <summary>
    /// The largest request the server accepts, in bytes.
    /// </summary>
    public const int MaximumRequestSize = 32 * 1024 * 1024;

    /// <summary>
    /// The longest option the server reads, in bytes.
    /// </summary>
    private const int MaximumOptionLength = 64 * 1024;

    /// <summary>
    /// The seconds a connection is silent before the server checks that the client is still there.
    /// </summary>
    internal const int KeepAliveIdleSeconds = 60;

    /// <summary>
    /// The seconds between two checks that the client did not answer.
    /// </summary>
    private const int KeepAliveIntervalSeconds = 10;

    /// <summary>
    /// The number of unanswered checks after which the connection is closed.
    /// </summary>
    private const int KeepAliveRetryCount = 6;

    private readonly IExportDevice m_device;
    private readonly string m_exportName;
    private readonly TcpListener m_listener;
    private readonly CancellationTokenSource m_stop = new();
    private readonly List<Task> m_connections = [];
    private readonly int m_maximumConnections;
    private readonly TimeSpan m_handshakeTimeout;
    private Task? m_acceptLoop;

    /// <summary>
    /// Creates a server for a disk.
    /// </summary>
    /// <param name="device">The disk to export.</param>
    /// <param name="endpoint">The address and port to listen on; port 0 picks a free port.</param>
    /// <param name="exportName">The name of the export; clients that ask for the default export get it as well.</param>
    /// <param name="maximumConnections">The number of connections served at a time; further connections are closed at once.</param>
    /// <param name="handshakeTimeout">The time a client has to finish the handshake and choose an export before the connection is closed.</param>
    public NbdServer(IExportDevice device, IPEndPoint endpoint, string exportName, int maximumConnections, TimeSpan handshakeTimeout)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumConnections, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(handshakeTimeout, TimeSpan.Zero);
        m_device = device;
        m_exportName = exportName;
        m_listener = new TcpListener(endpoint);
        m_maximumConnections = maximumConnections;
        m_handshakeTimeout = handshakeTimeout;
    }

    /// <summary>
    /// The address and port the server listens on, once started.
    /// </summary>
    public IPEndPoint LocalEndpoint => (IPEndPoint)m_listener.LocalEndpoint;

    /// <summary>
    /// Starts accepting connections.
    /// </summary>
    public void Start()
    {
        m_listener.Start();
        m_acceptLoop = AcceptLoopAsync(m_stop.Token);
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await m_listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var remote = client.Client.RemoteEndPoint?.ToString() ?? "an unknown address";
            lock (m_connections)
            {
                m_connections.RemoveAll(t => t.IsCompleted);
                if (m_connections.Count >= m_maximumConnections)
                {
                    Log.WriteWarningMessage(LOGTAG, "NbdTooManyClients", null, "NBD connection from {0} refused: {1} connections are open already", remote, m_connections.Count);
                    client.Dispose();
                    continue;
                }

                Log.WriteInformationMessage(LOGTAG, "NbdClientConnected", "NBD client connected from {0}", remote);
                m_connections.Add(HandleClientAsync(client, remote, cancellationToken));
            }
        }
    }

    /// <summary>
    /// Lets the system close the connection when the host of the client disappears without closing it.
    /// Otherwise an idle connection would hold one of the slots forever. A client that is idle but still there answers the checks.
    /// </summary>
    /// <param name="socket">The socket of the connection.</param>
    private static void EnableKeepAlive(Socket socket)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, KeepAliveIdleSeconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, KeepAliveIntervalSeconds);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, KeepAliveRetryCount);
    }

    private async Task HandleClientAsync(TcpClient client, string remote, CancellationToken cancellationToken)
    {
        using (client)
        {
            using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var inHandshake = true;
            try
            {
                client.NoDelay = true;
                EnableKeepAlive(client.Client);
                var stream = client.GetStream();

                // A client that connects and then stays silent would hold a connection forever
                handshake.CancelAfter(m_handshakeTimeout);
                var negotiated = await NegotiateAsync(stream, handshake.Token).ConfigureAwait(false);
                inHandshake = false;
                if (negotiated)
                    await TransmitAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException
                && inHandshake && handshake.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                Log.WriteWarningMessage(LOGTAG, "NbdHandshakeTimeout", null, "NBD connection from {0} closed: the handshake did not finish within {1}", remote, m_handshakeTimeout);
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or OperationCanceledException or InvalidDataException or SocketException)
            {
                if (!cancellationToken.IsCancellationRequested)
                    Log.WriteVerboseMessage(LOGTAG, "NbdClientClosed", "NBD connection closed: {0}", ex.Message);
            }
            catch (Exception ex)
            {
                Log.WriteWarningMessage(LOGTAG, "NbdClientFailed", ex, "NBD connection failed: {0}", ex.Message);
            }
        }
    }

    /// <summary>
    /// Runs the handshake and option haggling.
    /// </summary>
    /// <returns>True when the client entered the transmission phase.</returns>
    private async Task<bool> NegotiateAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var greeting = new byte[18];
        BinaryPrimitives.WriteUInt64BigEndian(greeting, InitPasswd);
        BinaryPrimitives.WriteUInt64BigEndian(greeting.AsSpan(8), OptionMagic);
        BinaryPrimitives.WriteUInt16BigEndian(greeting.AsSpan(16), FlagFixedNewstyle | FlagNoZeroes);
        await stream.WriteAsync(greeting, cancellationToken).ConfigureAwait(false);

        var clientFlags = BinaryPrimitives.ReadUInt32BigEndian(await ReadExactAsync(stream, 4, cancellationToken).ConfigureAwait(false));
        if ((clientFlags & ClientFlagFixedNewstyle) == 0)
            throw new InvalidDataException("The NBD client does not support the fixed newstyle handshake.");
        var noZeroes = (clientFlags & ClientFlagNoZeroes) != 0;

        while (true)
        {
            var header = await ReadExactAsync(stream, 16, cancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt64BigEndian(header) != OptionMagic)
                throw new InvalidDataException("The NBD client sent an invalid option.");
            var option = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8));
            var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(12));
            if (length > MaximumOptionLength)
                throw new InvalidDataException("The NBD client sent an option that is too long.");
            var data = await ReadExactAsync(stream, (int)length, cancellationToken).ConfigureAwait(false);

            switch (option)
            {
                case OptExportName:
                    if (!IsExportName(Encoding.UTF8.GetString(data)))
                        return false; // The protocol has no error reply for this option; the connection is closed

                    var reply = new byte[noZeroes ? 10 : 134];
                    BinaryPrimitives.WriteUInt64BigEndian(reply, (ulong)m_device.Size);
                    BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(8), TransmissionFlags);
                    await stream.WriteAsync(reply, cancellationToken).ConfigureAwait(false);
                    return true;

                case OptAbort:
                    await SendOptionReplyAsync(stream, option, RepAck, [], cancellationToken).ConfigureAwait(false);
                    return false;

                case OptList:
                    if (length != 0)
                    {
                        await SendOptionReplyAsync(stream, option, RepErrInvalid, [], cancellationToken).ConfigureAwait(false);
                        break;
                    }
                    var name = Encoding.UTF8.GetBytes(m_exportName);
                    var entry = new byte[4 + name.Length];
                    BinaryPrimitives.WriteUInt32BigEndian(entry, (uint)name.Length);
                    name.CopyTo(entry, 4);
                    await SendOptionReplyAsync(stream, option, RepServer, entry, cancellationToken).ConfigureAwait(false);
                    await SendOptionReplyAsync(stream, option, RepAck, [], cancellationToken).ConfigureAwait(false);
                    break;

                case OptInfo:
                case OptGo:
                    if (data.Length < 6)
                    {
                        await SendOptionReplyAsync(stream, option, RepErrInvalid, [], cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    var nameLength = BinaryPrimitives.ReadUInt32BigEndian(data);
                    if (nameLength > data.Length - 6 || data.Length != 6 + nameLength + 2 * BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4 + (int)nameLength)))
                    {
                        await SendOptionReplyAsync(stream, option, RepErrInvalid, [], cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    if (!IsExportName(Encoding.UTF8.GetString(data, 4, (int)nameLength)))
                    {
                        await SendOptionReplyAsync(stream, option, RepErrUnknown, Encoding.UTF8.GetBytes("Unknown export"), cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    var info = new byte[12];
                    BinaryPrimitives.WriteUInt16BigEndian(info, InfoExport);
                    BinaryPrimitives.WriteUInt64BigEndian(info.AsSpan(2), (ulong)m_device.Size);
                    BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(10), TransmissionFlags);
                    await SendOptionReplyAsync(stream, option, RepInfo, info, cancellationToken).ConfigureAwait(false);

                    var blockSize = new byte[14];
                    BinaryPrimitives.WriteUInt16BigEndian(blockSize, InfoBlockSize);
                    BinaryPrimitives.WriteUInt32BigEndian(blockSize.AsSpan(2), MinimumBlockSize);
                    BinaryPrimitives.WriteUInt32BigEndian(blockSize.AsSpan(6), 4096);
                    BinaryPrimitives.WriteUInt32BigEndian(blockSize.AsSpan(10), MaximumRequestSize);
                    await SendOptionReplyAsync(stream, option, RepInfo, blockSize, cancellationToken).ConfigureAwait(false);

                    await SendOptionReplyAsync(stream, option, RepAck, [], cancellationToken).ConfigureAwait(false);
                    if (option == OptGo)
                        return true;
                    break;

                default:
                    // Includes structured replies and TLS, so the client falls back to simple replies without TLS
                    await SendOptionReplyAsync(stream, option, RepErrUnsupported, [], cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }

    private bool IsExportName(string name)
        => name.Length == 0 || string.Equals(name, m_exportName, StringComparison.Ordinal);

    private ushort TransmissionFlags
        => (ushort)(TransmitHasFlags | TransmitSendFlush | TransmitSendFua | (m_device.ReadOnly ? TransmitReadOnly : 0));

    private static async Task SendOptionReplyAsync(NetworkStream stream, uint option, uint type, byte[] data, CancellationToken cancellationToken)
    {
        var reply = new byte[20 + data.Length];
        BinaryPrimitives.WriteUInt64BigEndian(reply, OptionReplyMagic);
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(8), option);
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(12), type);
        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(16), (uint)data.Length);
        data.CopyTo(reply, 20);
        await stream.WriteAsync(reply, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Serves requests until the client disconnects. Requests are handled one at a time.
    /// </summary>
    private async Task TransmitAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var header = new byte[28];
        while (true)
        {
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32BigEndian(header) != RequestMagic)
                throw new InvalidDataException("The NBD client sent an invalid request.");

            var flags = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
            var type = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6));
            var cookie = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
            var offset = BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(16));
            var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(24));

            var inRange = length <= MaximumRequestSize && offset <= (ulong)m_device.Size && offset + length <= (ulong)m_device.Size;

            switch (type)
            {
                case CmdRead:
                    if (!inRange)
                    {
                        await SendReplyAsync(stream, cookie, ErrInvalid, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
                        break;
                    }

                    var buffer = new byte[length];
                    uint readError = 0;
                    try
                    {
                        await m_device.ReadAsync((long)offset, buffer, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.WriteWarningMessage(LOGTAG, "NbdReadFailed", ex, "Reading {0} bytes at {1} failed: {2}", length, offset, ex.Message);
                        readError = ErrIo;
                    }
                    await SendReplyAsync(stream, cookie, readError, readError == 0 ? buffer : ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
                    break;

                case CmdWrite:
                    // The data follows the request; a request too large to read is a protocol error
                    if (length > MaximumRequestSize)
                        throw new InvalidDataException("The NBD client sent a write that is too large.");
                    var data = new byte[length];
                    await stream.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);

                    uint writeError = 0;
                    if (m_device.ReadOnly)
                        writeError = ErrPerm;
                    else if (!inRange)
                        writeError = ErrInvalid;
                    else
                    {
                        try
                        {
                            await m_device.WriteAsync((long)offset, data, cancellationToken).ConfigureAwait(false);
                            if ((flags & CommandFlagFua) != 0)
                                await m_device.FlushAsync(cancellationToken).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            Log.WriteWarningMessage(LOGTAG, "NbdWriteFailed", ex, "Writing {0} bytes at {1} failed: {2}", length, offset, ex.Message);
                            writeError = ErrIo;
                        }
                    }
                    await SendReplyAsync(stream, cookie, writeError, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
                    break;

                case CmdFlush:
                    uint flushError = 0;
                    try
                    {
                        await m_device.FlushAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Log.WriteWarningMessage(LOGTAG, "NbdFlushFailed", ex, "Flushing failed: {0}", ex.Message);
                        flushError = ErrIo;
                    }
                    await SendReplyAsync(stream, cookie, flushError, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
                    break;

                case CmdDisconnect:
                    return;

                default:
                    await SendReplyAsync(stream, cookie, ErrInvalid, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
    }

    private static async Task SendReplyAsync(NetworkStream stream, ulong cookie, uint error, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        var header = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(header, SimpleReplyMagic);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), error);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(8), cookie);
        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (!data.IsEmpty)
            await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadExactAsync(NetworkStream stream, int length, CancellationToken cancellationToken)
    {
        var buffer = new byte[length];
        await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer;
    }

    /// <summary>
    /// Stops the server and closes all connections.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        await m_stop.CancelAsync().ConfigureAwait(false);
        m_listener.Stop();

        Task[] pending;
        lock (m_connections)
            pending = [.. m_connections];
        try
        {
            if (m_acceptLoop != null)
                await m_acceptLoop.ConfigureAwait(false);
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        m_stop.Dispose();
    }
}
