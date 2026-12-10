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
/// Remembers the ids of the most recent command messages, so a command that is sent again is refused.
/// The message id is bound into the encrypted payload of a command, so a recorded command can only be
/// replayed with the id it was sent with. The list is bounded and kept in memory: a command can be
/// replayed after a restart, or after more than <paramref name="capacity"/> other commands.
/// </summary>
/// <param name="capacity">The number of message ids to remember</param>
public sealed class SeenMessageTracker(int capacity)
{
    /// <summary>
    /// The lock guarding the collections
    /// </summary>
    private readonly object _lock = new();
    /// <summary>
    /// The remembered message ids
    /// </summary>
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    /// <summary>
    /// The remembered message ids, oldest first
    /// </summary>
    private readonly Queue<string> _order = new();

    /// <summary>
    /// Records a message id
    /// </summary>
    /// <param name="messageId">The message id</param>
    /// <returns><c>true</c> if the id has not been seen before; <c>false</c> if it is a repeat</returns>
    public bool TryAdd(string messageId)
    {
        lock (_lock)
        {
            if (!_seen.Add(messageId))
                return false;

            _order.Enqueue(messageId);
            while (_order.Count > capacity)
                _seen.Remove(_order.Dequeue());

            return true;
        }
    }
}
