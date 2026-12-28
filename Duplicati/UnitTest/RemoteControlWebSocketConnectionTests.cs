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
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.RemoteControl;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the websocket connection to the remote server, against a server in the test
/// </summary>
[TestFixture]
[Category("RemoteControl")]
public class RemoteControlWebSocketConnectionTests
{
    /// <summary>
    /// The time allowed for each step
    /// </summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Receives a message, or null if the connection is closed
    /// </summary>
    private static async Task<string?> ReceiveAsync(WebSocket socket)
    {
        using var cts = new CancellationTokenSource(Timeout);
        using var message = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cts.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;

            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(message.ToArray());
        }
    }

    private static Task SendAsync(WebSocket socket, string message, bool endOfMessage = true)
        => socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, endOfMessage, CancellationToken.None);

    [Test]
    public async Task ExchangesMessagesOfAnySize()
    {
        using var server = new RemoteControlReconnectDelayTests.WebsocketServer();
        var accept = server.NextConnectionAsync(Timeout);
        using var client = await WebSocketConnection.ConnectAsync(new Uri(server.Url), CancellationToken.None);
        using var connection = await accept;

        var received = new List<string>();
        var run = client.RunAsync(received.Add);

        // Larger than the receive buffer, with characters that take several bytes
        var large = string.Concat(Enumerable.Repeat("日本語 text ", 20_000));
        var toServer = Enumerable.Range(0, 50).Select(x => $"message {x}").Append(large).Append(string.Empty).ToList();
        foreach (var message in toServer)
            Assert.That(client.Send(message), Is.True);
        foreach (var message in toServer)
            Assert.That(await ReceiveAsync(connection.Socket), Is.EqualTo(message));

        await SendAsync(connection.Socket, large);
        await SendAsync(connection.Socket, "in ", endOfMessage: false);
        await SendAsync(connection.Socket, "parts");
        await connection.Socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "restarting", CancellationToken.None);

        Assert.That(await run.WaitAsync(Timeout), Does.Contain("EndpointUnavailable").And.Contain("restarting"));
        Assert.That(received, Is.EqualTo(new[] { large, "in parts" }));
        Assert.That(await ReceiveAsync(connection.Socket), Is.Null, "The client should confirm that the connection is closed");
        Assert.That(client.Send("too late"), Is.False);
    }

    [Test]
    public async Task ClosingSendsTheQueuedMessagesFirst()
    {
        using var server = new RemoteControlReconnectDelayTests.WebsocketServer();
        var accept = server.NextConnectionAsync(Timeout);
        using var client = await WebSocketConnection.ConnectAsync(new Uri(server.Url), CancellationToken.None);
        using var connection = await accept;

        client.Send("last");
        client.Close("done");
        var run = client.RunAsync(_ => { });

        Assert.That(await ReceiveAsync(connection.Socket), Is.EqualTo("last"));
        Assert.That(await ReceiveAsync(connection.Socket), Is.Null);
        Assert.That(connection.Socket.CloseStatusDescription, Is.EqualTo("done"));

        // The server does not confirm, and the client does not wait forever
        Assert.That(await run.WaitAsync(Timeout), Does.Contain("done").And.Contain("without confirmation"));
    }

    [Test]
    public async Task ALostConnectionIsReported()
    {
        using var server = new RemoteControlReconnectDelayTests.WebsocketServer();
        var accept = server.NextConnectionAsync(Timeout);
        using var client = await WebSocketConnection.ConnectAsync(new Uri(server.Url), CancellationToken.None);
        using var connection = await accept;

        var run = client.RunAsync(_ => { });
        connection.Tcp.Client.Close(0);

        Assert.That(async () => await run.WaitAsync(Timeout), Throws.InstanceOf<WebSocketException>());
    }

    [Test]
    public async Task ConnectingToAServerThatDoesNotReplyTimesOut()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var connect = WebSocketConnection.ConnectAsync(new Uri($"ws://{listener.LocalEndpoint}/"), CancellationToken.None);
            await Task.WhenAny(connect, Task.Delay(WebSocketConnection.ConnectTimeout + Timeout));
            Assert.That(async () => await connect.WaitAsync(TimeSpan.Zero), Throws.InstanceOf<TimeoutException>().With.Message.Contains("did not reply"));
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// Goes through the handshake, a control request, and the disconnect that the server asks for
    /// </summary>
    [Test]
    public async Task AuthenticatesAndStaysDisconnectedWhenTheServerAsks()
    {
        using var server = new RemoteControlReconnectDelayTests.WebsocketServer();
        using var serverKey = RSA.Create(2048);
        var now = DateTimeOffset.UtcNow;
        var states = new List<KeepRemoteConnection.ConnectionState>();
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? newToken = null;

        using var client = KeepRemoteConnection.CreateRemoteListener(
            server.Url, "old-token", server.Url,
            [new MiniServerCertificate("hash", serverKey.ExportRSAPublicKeyPem(), now, now.AddDays(1))],
            null, true, CancellationToken.None,
            metadata => Task.FromResult(metadata),
            data => { newToken = data.JWT; return Task.CompletedTask; },
            control =>
            {
                control.Respond(new ControlResponseMessage(true, null, null));
                control.RequestDisconnect(DateTimeOffset.UtcNow.AddHours(1));
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask);
        client.StateChanged += (_, state) =>
        {
            lock (states)
                states.Add(state);
            if (state == KeepRemoteConnection.ConnectionState.NotConnected)
                disconnected.TrySetResult();
        };

        using var connection = await server.NextConnectionAsync(Timeout);
        var envelope = new EnvelopedMessage { From = "server", To = "client", Type = "welcome", MessageId = "1", Payload = null, ErrorMessage = null };
        string Serialize<T>(T value) => JsonSerializer.Serialize(value, KeepRemoteConnection.JsonOptions);

        await SendAsync(connection.Socket, Serialize(envelope with { Payload = Serialize(new WelcomeMessage("hash", "test", "1.0", [2])) }));

        var auth = TransportHelper.ParseFromEncryptedMessage((await ReceiveAsync(connection.Socket))!, serverKey).GetPayload<AuthMessage>()!;
        Assert.That(auth.Token, Is.EqualTo("old-token"));

        using var clientKey = RSA.Create();
        clientKey.ImportFromPem(auth.PublicKey);
        await SendAsync(connection.Socket, TransportHelper.CreateEncryptedMessage(
            envelope with { Type = "auth", MessageId = "2", Payload = Serialize(new AuthResultMessage(true, true, "new-token")) }, clientKey));
        await SendAsync(connection.Socket, TransportHelper.CreateEncryptedMessage(
            envelope with { Type = "control", MessageId = "3", Payload = Serialize(new ControlRequestMessage("test", [])) }, clientKey));

        var response = TransportHelper.ParseFromEncryptedMessage((await ReceiveAsync(connection.Socket))!, serverKey);
        Assert.That(response.MessageId, Is.EqualTo("3"));
        Assert.That(response.GetPayload<ControlResponseMessage>()!.Success, Is.True);
        Assert.That(newToken, Is.EqualTo("new-token"));

        Assert.That(await ReceiveAsync(connection.Socket), Is.Null);
        await connection.Socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await disconnected.Task.WaitAsync(Timeout);

        Assert.That(client.State, Is.EqualTo(KeepRemoteConnection.ConnectionState.NotConnected));
        Assert.That(client.AutoReconnectDisabledUntil, Is.Not.Null);
        lock (states)
            Assert.That(states, Is.EqualTo(new[]
            {
                KeepRemoteConnection.ConnectionState.WelcomeReceived,
                KeepRemoteConnection.ConnectionState.Authenticated,
                KeepRemoteConnection.ConnectionState.NotConnected
            }));
    }

    /// <summary>
    /// A message that cannot be processed ends the connection, and the client reports the error to the server
    /// </summary>
    [Test]
    public async Task AnInvalidMessageClosesTheConnection()
    {
        using var server = new RemoteControlReconnectDelayTests.WebsocketServer();
        using var client = KeepRemoteConnection.CreateRemoteListener(
            server.Url, "token", server.Url, [], null, true, CancellationToken.None,
            metadata => Task.FromResult(metadata), _ => Task.CompletedTask, _ => Task.CompletedTask, _ => Task.CompletedTask);

        using var connection = await server.NextConnectionAsync(Timeout);
        await SendAsync(connection.Socket, "not json");

        Assert.That(await ReceiveAsync(connection.Socket), Is.Null);
        Assert.That(connection.Socket.CloseStatusDescription, Is.EqualTo("Error"));
    }
}
