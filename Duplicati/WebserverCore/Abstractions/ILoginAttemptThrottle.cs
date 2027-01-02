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
namespace Duplicati.WebserverCore.Abstractions;

/// <summary>
/// Throttles password verification attempts to slow down brute-force attacks.
/// </summary>
public interface ILoginAttemptThrottle
{
    /// <summary>
    /// Runs a password verification, after waiting for any delay imposed by previous failed attempts.
    /// Verifications are serialized, so parallel requests cannot bypass the delay.
    /// </summary>
    /// <param name="verify">The verification callback, returning <c>true</c> if the password was accepted.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <param name="keepFailures">Called when the password was accepted, returning <c>true</c> if the failed attempts must
    /// still count. A password that gives less access must not be a way to reset the delay for guessing one that gives more.</param>
    /// <returns>The result of the verification callback.</returns>
    /// <exception cref="Exceptions.TooManyRequestsException">Thrown if too many attempts are already waiting.</exception>
    Task<bool> VerifyAsync(Func<bool> verify, CancellationToken ct, Func<bool>? keepFailures = null);
}
