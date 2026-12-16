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

namespace Duplicati.Library.RemoteControl;

/// <summary>
/// Picks random delays for reconnecting to the remote server. All clients of a server lose the
/// connection at the same time when it restarts, and without the randomness they would also
/// reconnect at the same time.
/// </summary>
internal static class ReconnectDelay
{
    /// <summary>
    /// The shortest delay after a disconnect. The websocket client uses up to a second
    /// to finish closing the old connection, and cannot be started again before that.
    /// </summary>
    internal static readonly TimeSpan MinimumAfterDisconnect = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The longest delay after a disconnect
    /// </summary>
    internal static readonly TimeSpan MaximumAfterDisconnect = TimeSpan.FromSeconds(45);

    /// <summary>
    /// The shortest delay after a failed attempt to connect
    /// </summary>
    internal static readonly TimeSpan MinimumAfterFailedConnect = TimeSpan.FromSeconds(45);

    /// <summary>
    /// The longest delay after a failed attempt to connect
    /// </summary>
    internal static readonly TimeSpan MaximumAfterFailedConnect = TimeSpan.FromSeconds(75);

    /// <summary>
    /// Gets a random delay to use after an established connection has ended
    /// </summary>
    /// <returns>The delay to use</returns>
    public static TimeSpan NextAfterDisconnect()
        => Next(MinimumAfterDisconnect, MaximumAfterDisconnect);

    /// <summary>
    /// Gets a random delay to use after a failed attempt to connect
    /// </summary>
    /// <returns>The delay to use</returns>
    public static TimeSpan NextAfterFailedConnect()
        => Next(MinimumAfterFailedConnect, MaximumAfterFailedConnect);

    /// <summary>
    /// Gets a random delay between two limits
    /// </summary>
    /// <param name="minimum">The shortest delay</param>
    /// <param name="maximum">The longest delay</param>
    /// <returns>The random delay</returns>
    private static TimeSpan Next(TimeSpan minimum, TimeSpan maximum)
        => minimum + (maximum - minimum) * Random.Shared.NextDouble();
}
