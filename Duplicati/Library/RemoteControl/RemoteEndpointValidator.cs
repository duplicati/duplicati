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
/// Checks the endpoints the remote control uses. The machine is registered, claimed and controlled
/// through them, so they must be protected by TLS: anyone who can change an unprotected response can
/// take over the machine. A server on the machine itself is accepted without TLS, for local testing.
/// </summary>
public static class RemoteEndpointValidator
{
    /// <summary>
    /// Checks if the url is protected by TLS, or is on this machine
    /// </summary>
    /// <param name="url">The url to check</param>
    /// <returns><c>true</c> if the url can be used; <c>false</c> otherwise</returns>
    public static bool IsSecure(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeWss)
            return true;

        return (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeWs) && uri.IsLoopback;
    }

    /// <summary>
    /// Requires that the url is protected by TLS, or is on this machine
    /// </summary>
    /// <param name="url">The url to check</param>
    /// <param name="name">The name of the url, for the error message</param>
    /// <exception cref="InvalidOperationException">Thrown if the url cannot be used</exception>
    public static void RequireSecure(string? url, string name)
    {
        // The url is not in the message, as it can carry a token
        if (!IsSecure(url))
            throw new InvalidOperationException($"The {name} is not a valid https or wss url, and is refused");
    }

    /// <summary>
    /// Requires that the endpoints in the data from a claim are protected by TLS, or are on this machine
    /// </summary>
    /// <param name="data">The data from the claim</param>
    /// <exception cref="InvalidOperationException">Thrown if an endpoint cannot be used</exception>
    public static void RequireSecure(ClaimedClientData data)
    {
        RequireSecure(data.ServerUrl, "server url");
        RequireSecure(data.CertificateUrl, "certificate url");
    }
}
