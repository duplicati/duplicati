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

using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;

namespace Duplicati.Library.RemoteControl;

/// <summary>
/// A single websocket connection that exchanges text messages with the server.
/// It is not used again after it has ended; the caller makes a new connection.
/// </summary>
internal sealed class WebSocketConnection : IDisposable
{
    /// <summary>
    /// The time to wait for the server when connecting. This covers the name lookup,
    /// any proxy, TLS and the websocket upgrade, so it allows for a slow link.
    /// </summary>
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The time to wait for the queued messages to be sent and the server to confirm that the connection is closed
    /// </summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The websocket
    /// </summary>
    private readonly ClientWebSocket _socket = new();

    /// <summary>
    /// The messages to send, as a websocket can only send one message at a time
    /// </summary>
    private readonly Channel<string> _outgoing = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>
    /// The token source that ends the connection without waiting for the server
    /// </summary>
    private readonly CancellationTokenSource _cancellationTokenSource;

    /// <summary>
    /// The reason this side closed the connection, or null if it did not
    /// </summary>
    private string? _closeReason;

    /// <summary>
    /// The error that stopped the sending of messages, if any
    /// </summary>
    private Exception? _sendError;

    /// <summary>
    /// Creates a new connection
    /// </summary>
    /// <param name="cancellationToken">The token that ends the connection</param>
    private WebSocketConnection(CancellationToken cancellationToken)
        => _cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

    /// <summary>
    /// Connects to a server
    /// </summary>
    /// <param name="uri">The address of the server</param>
    /// <param name="cancellationToken">The token that ends the connection, also after this method has returned</param>
    /// <returns>The connection</returns>
    public static async Task<WebSocketConnection> ConnectAsync(Uri uri, CancellationToken cancellationToken)
    {
        var connection = new WebSocketConnection(cancellationToken);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);
            await connection._socket.ConnectAsync(uri, timeout.Token).ConfigureAwait(false);
            return connection;
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            connection.Dispose();
            throw new TimeoutException($"The server did not reply within {ConnectTimeout.TotalSeconds} seconds", ex);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Queues a message to be sent
    /// </summary>
    /// <param name="message">The message to send</param>
    /// <returns>False if the connection is closed</returns>
    public bool Send(string message)
        => _outgoing.Writer.TryWrite(message);

    /// <summary>
    /// Closes the connection, after the messages that are already queued have been sent
    /// </summary>
    /// <param name="reason">The reason to report to the server</param>
    public void Close(string reason)
    {
        Interlocked.CompareExchange(ref _closeReason, reason, null);
        StopSending();
    }

    /// <summary>
    /// Runs the connection until it has ended
    /// </summary>
    /// <param name="onMessage">The callback for each received message. The next message is received when it returns.</param>
    /// <returns>A description of how the connection was closed; the task fails if the connection was lost</returns>
    public async Task<string> RunAsync(Action<string> onMessage)
    {
        var sender = SendQueuedMessagesAsync();
        try
        {
            await ReceiveMessagesAsync(onMessage).ConfigureAwait(false);
            return _closeReason == null
                ? $"Closed by the server, status: {_socket.CloseStatus}, description: {_socket.CloseStatusDescription}"
                : $"Closed by this client: {_closeReason}";
        }
        catch (Exception) when (_closeReason != null)
        {
            return $"Closed by this client: {_closeReason}, without confirmation from the server";
        }
        catch (OperationCanceledException) when (_sendError != null)
        {
            throw new WebSocketException("Failed to send a message", _sendError);
        }
        finally
        {
            StopSending();
            await sender.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Receives messages until the server closes the connection
    /// </summary>
    /// <param name="onMessage">The callback for each message</param>
    private async Task ReceiveMessagesAsync(Action<string> onMessage)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer.AsMemory(), _cancellationTokenSource.Token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return;

            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                onMessage(text);
            }
        }
    }

    /// <summary>
    /// Sends the queued messages until there are no more to come, and then closes this side of the connection.
    /// This method does not throw.
    /// </summary>
    private async Task SendQueuedMessagesAsync()
    {
        var token = _cancellationTokenSource.Token;
        try
        {
            await foreach (var message in _outgoing.Reader.ReadAllAsync(token).ConfigureAwait(false))
                await _socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, token).ConfigureAwait(false);

            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, _closeReason, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Nothing can be sent anymore, so end the connection, and let the receiver report it
            _sendError = ex;
            _outgoing.Writer.TryComplete();
            try
            {
                await _cancellationTokenSource.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The connection has already ended
            }
        }
    }

    /// <summary>
    /// Makes the sender finish the queued messages and close the connection
    /// </summary>
    private void StopSending()
    {
        if (!_outgoing.Writer.TryComplete())
            return;

        try
        {
            _cancellationTokenSource.CancelAfter(CloseTimeout);
        }
        catch (ObjectDisposedException)
        {
            // The connection has already ended
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _outgoing.Writer.TryComplete();
        _socket.Dispose();
        _cancellationTokenSource.Dispose();
    }
}
