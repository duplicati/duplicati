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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.RemoteControl;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// All clients lose the connection when the remote server restarts, so each client
/// waits a random time before it connects again
/// </summary>
[NonParallelizable]
public class RemoteControlReconnectDelayTests
{
    /// <summary>
    /// Extra time allowed for making the connection, on a slow test machine
    /// </summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The number of clients to disconnect at the same time
    /// </summary>
    private const int ClientCount = 8;

    /// <summary>
    /// The least time expected between the first and the last client to come back. With this many
    /// clients, the chance that random delays are closer than this is less than one in a million.
    /// </summary>
    private static readonly TimeSpan MinimumSpread = TimeSpan.FromSeconds(1);

    /// <summary>
    /// A connection accepted by the server, with the socket below it so the test can cut it off
    /// </summary>
    /// <param name="Socket">The websocket</param>
    /// <param name="Tcp">The connection the websocket runs on</param>
    internal sealed record Connection(WebSocket Socket, TcpClient Tcp) : IDisposable
    {
        public void Dispose()
        {
            Socket.Dispose();
            Tcp.Dispose();
        }
    }

    /// <summary>
    /// A server that accepts websocket connections and hands them to the test
    /// </summary>
    internal sealed class WebsocketServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        /// <summary>The address to connect to</summary>
        public string Url { get; }

        public WebsocketServer()
        {
            _listener.Start();
            Url = $"ws://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
        }

        /// <summary>
        /// Waits for the next connection
        /// </summary>
        /// <param name="timeout">The time to wait for it</param>
        /// <returns>The connection</returns>
        public async Task<Connection> NextConnectionAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            var tcp = await _listener.AcceptTcpClientAsync(cts.Token);
            var stream = tcp.GetStream();

            // The client sends nothing after the headers until the server has replied
            var request = string.Empty;
            var buffer = new byte[4096];
            while (!request.EndsWith("\r\n\r\n"))
            {
                var read = await stream.ReadAsync(buffer, cts.Token);
                if (read == 0)
                    throw new IOException("The client went away during the handshake");
                request += Encoding.ASCII.GetString(buffer, 0, read);
            }

            var key = Regex.Match(request, @"^Sec-WebSocket-Key:\s*(\S+)", RegexOptions.Multiline | RegexOptions.IgnoreCase).Groups[1].Value;
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), cts.Token);

            return new Connection(WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true }), tcp);
        }

        public void Dispose()
            => _listener.Stop();
    }

    /// <summary>
    /// Connects a client, ends the connection, and measures the time until the client is back
    /// </summary>
    /// <param name="endConnection">The method that ends the connection from the server side</param>
    /// <returns>The time the client waited</returns>
    private static async Task<TimeSpan> MeasureReconnectAsync(Func<Connection, Task> endConnection)
    {
        using var server = new WebsocketServer();
        using var connection = KeepRemoteConnection.CreateRemoteListener(
            server.Url, "token", server.Url, [], null, true, CancellationToken.None,
            metadata => Task.FromResult(metadata),
            _ => Task.CompletedTask,
            _ => Task.CompletedTask,
            _ => Task.CompletedTask);

        using var first = await server.NextConnectionAsync(Slack);
        var waited = Stopwatch.StartNew();
        await endConnection(first);

        using var second = await server.NextConnectionAsync(ReconnectDelay.MaximumAfterDisconnect + Slack);
        TestContext.Progress.WriteLine($"Reconnected after {waited.Elapsed}");
        return waited.Elapsed;
    }

    /// <summary>
    /// Ends the connection of several clients at the same time, and checks that they do not all come back at once
    /// </summary>
    /// <param name="endConnection">The method that ends a connection from the server side</param>
    private static async Task AssertClientsAreSpreadOutAsync(Func<Connection, Task> endConnection)
    {
        var waited = await Task.WhenAll(Enumerable.Range(0, ClientCount).Select(_ => MeasureReconnectAsync(endConnection)));

        Assert.That(waited, Has.All.InRange(ReconnectDelay.MinimumAfterDisconnect, ReconnectDelay.MaximumAfterDisconnect + Slack));
        Assert.That(waited.Max() - waited.Min(), Is.GreaterThan(MinimumSpread));
    }

    [Test]
    [Category("RemoteControl")]
    public void DelaysAreSpreadOverTheWholeRange()
    {
        AssertSpread(ReconnectDelay.NextAfterDisconnect, ReconnectDelay.MinimumAfterDisconnect, ReconnectDelay.MaximumAfterDisconnect);
        AssertSpread(ReconnectDelay.NextAfterFailedConnect, ReconnectDelay.MinimumAfterFailedConnect, ReconnectDelay.MaximumAfterFailedConnect);
    }

    private static void AssertSpread(Func<TimeSpan> next, TimeSpan minimum, TimeSpan maximum)
    {
        var delays = Enumerable.Range(0, 1000).Select(_ => next()).ToList();
        var quarter = (maximum - minimum) / 4;

        Assert.That(delays, Has.All.InRange(minimum, maximum));
        Assert.That(delays.Min(), Is.LessThan(minimum + quarter));
        Assert.That(delays.Max(), Is.GreaterThan(maximum - quarter));
    }

    [Test]
    [Category("RemoteControl")]
    public Task WaitsBeforeReconnectingWhenTheServerClosesTheConnection()
        => AssertClientsAreSpreadOutAsync(async connection =>
        {
            // Let the client finish connecting
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            await CloseAsync(connection);
        });

    [Test]
    [Category("RemoteControl")]
    public Task WaitsBeforeReconnectingWhenTheServerClosesTheConnectionImmediately()
        => AssertClientsAreSpreadOutAsync(CloseAsync);

    private static Task CloseAsync(Connection connection)
        => connection.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Server shutting down", CancellationToken.None);

    [Test]
    [Category("RemoteControl")]
    public Task WaitsBeforeReconnectingWhenTheConnectionIsLost()
    {
        return AssertClientsAreSpreadOutAsync(async connection =>
        {
            // Let the client finish connecting; the wait after a failed connect is longer
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            connection.Tcp.Client.Close(0);
        });
    }
}
