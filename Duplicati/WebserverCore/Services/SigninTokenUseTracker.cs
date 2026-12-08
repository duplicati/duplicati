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
using Duplicati.WebserverCore.Abstractions;

namespace Duplicati.WebserverCore.Services;

/// <summary>
/// Remembers the used signin tokens in memory until they expire.
/// The list is lost when the server restarts, so a token can be used once more after a restart, if it has not expired.
/// </summary>
/// <param name="clockSkew">The time a token is still accepted after it has expired, during which it must be remembered.</param>
public class SigninTokenUseTracker(TimeSpan clockSkew) : ISigninTokenUseTracker
{
    /// <summary>
    /// The lock guarding the list of used tokens
    /// </summary>
    private readonly object _lock = new();

    /// <summary>
    /// The used tokens and the time they can be forgotten
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> _used = new();

    /// <inheritdoc/>
    public bool TryMarkUsed(string tokenId, DateTimeOffset expiration)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            // The list only holds tokens that are still valid, so it stays small
            foreach (var expired in _used.Where(x => x.Value < now).Select(x => x.Key).ToList())
                _used.Remove(expired);

            return _used.TryAdd(tokenId, expiration + clockSkew);
        }
    }
}
