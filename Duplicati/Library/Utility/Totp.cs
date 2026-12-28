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
using System.Globalization;
using System.Security.Cryptography;

namespace Duplicati.Library.Utility;

/// <summary>
/// Computes time-based one-time passwords (RFC 6238) with the profile that
/// authenticator apps use: HMAC-SHA1, 30 second steps and 6 digits.
/// This lets a scheduled backup log in to an account with two-factor
/// authentication from the secret the account was enrolled with.
/// </summary>
public static class Totp
{
    /// <summary>
    /// The number of seconds a code is valid
    /// </summary>
    public const int StepSeconds = 30;

    /// <summary>
    /// The number of digits in a code
    /// </summary>
    public const int Digits = 6;

    /// <summary>
    /// The characters of the base32 encoding (RFC 4648)
    /// </summary>
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>
    /// Computes the code for a point in time
    /// </summary>
    /// <param name="secret">The base32 secret, as shown when two-factor authentication is set up</param>
    /// <param name="time">The time to compute the code for</param>
    /// <returns>The code, zero padded to 6 digits</returns>
    /// <exception cref="FormatException">Thrown when the secret is empty or is not base32</exception>
    public static string Compute(string secret, DateTimeOffset time)
    {
        Span<byte> counter = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, time.ToUnixTimeSeconds() / StepSeconds);

        // The last 4 bits of the hash select the 31 bits that make up the code (RFC 4226, section 5.3)
        var hash = HMACSHA1.HashData(DecodeSecret(secret), counter);
        var number = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(hash[^1] & 0xf)) & int.MaxValue;
        return (number % 1_000_000).ToString("D" + Digits, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Decodes a base32 secret as authenticator apps present it:
    /// in upper or lower case, with spaces, dashes and padding ignored
    /// </summary>
    /// <param name="secret">The secret to decode</param>
    /// <returns>The raw key</returns>
    /// <exception cref="FormatException">Thrown when the secret is empty or is not base32</exception>
    public static byte[] DecodeSecret(string secret)
    {
        var result = new List<byte>(secret.Length * 5 / 8);
        var buffer = 0;
        var bits = 0;
        foreach (var c in secret)
        {
            if (c == ' ' || c == '-' || c == '=')
                continue;

            var index = Base32Alphabet.IndexOf(char.ToUpperInvariant(c));
            if (index < 0)
                throw new FormatException($"The two-factor secret contains an invalid character '{c}'");

            buffer = (buffer << 5) | index;
            bits += 5;
            if (bits >= 8)
            {
                bits -= 8;
                result.Add((byte)(buffer >> bits));
                buffer &= (1 << bits) - 1;
            }
        }

        if (result.Count == 0)
            throw new FormatException("The two-factor secret is empty");

        return result.ToArray();
    }
}
