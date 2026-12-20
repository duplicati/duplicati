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
using System.Text;
using Mono.Unix;

namespace Duplicati.Library.Common.IO;

/// <summary>
/// File names on Linux are byte strings and need not be valid UTF-8, but .NET lists them as
/// UTF-8 text and replaces the bytes it cannot decode with U+FFFD, so such a file can neither be
/// found again nor restored. Duplicati therefore writes each byte that is not part of valid UTF-8
/// as a character in the private use range U+EF80 to U+EFFF (U+EF00 plus the byte). A real
/// character in that range is written as its three UTF-8 bytes, each in the same way. Every byte
/// string then has exactly one text form, which maps back to the same bytes, and names that are
/// valid UTF-8 outside that range keep the text they always had.
/// The form is used on Linux and macOS (see <see cref="IsInUse"/>). macOS does not let a name be
/// invalid UTF-8, but a real character in that range is written in the same way, so a backup made
/// on one of the two systems is read the same on the other.
/// </summary>
public static class RawFileName
{
    /// <summary>The first character used for a byte</summary>
    public const char FirstEscape = '';

    /// <summary>The last character used for a byte</summary>
    public const char LastEscape = '';

    /// <summary>The offset from a byte to the character that stands for it</summary>
    private const int EscapeBase = 0xEF00;

    /// <summary>The encoding Mono.Unix uses for file names: a byte that is not valid UTF-8 is written as U+0000 followed by the byte</summary>
    private static readonly UnixEncoding MonoEncoding = new();

    /// <summary>
    /// <c>true</c> on the systems where names are bytes and paths are written in this form: Linux and macOS.
    /// On Windows a name is UTF-16, so the form is neither written nor read there.
    /// </summary>
    public static bool IsInUse => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    /// <summary>
    /// Returns <c>true</c> if the text holds a character that stands for a byte
    /// </summary>
    /// <param name="text">The text to examine</param>
    /// <returns><c>true</c> if the text holds a character in U+EF80 to U+EFFF</returns>
    public static bool HasEscapes(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        foreach (var c in text)
            if (c >= FirstEscape && c <= LastEscape)
                return true;
        return false;
    }

    /// <summary>
    /// Returns the text form of a name given as bytes
    /// </summary>
    /// <param name="raw">The bytes of the name</param>
    /// <returns>The text form</returns>
    public static string Encode(ReadOnlySpan<byte> raw)
    {
        var sb = new StringBuilder(raw.Length);
        var i = 0;
        while (i < raw.Length)
        {
            var length = ValidSequenceLength(raw[i..], out var scalar);
            if (length > 0 && !(scalar >= FirstEscape && scalar <= LastEscape))
            {
                if (scalar < 0x10000)
                    sb.Append((char)scalar);
                else
                    sb.Append(char.ConvertFromUtf32(scalar));
            }
            else
            {
                // An invalid byte, or a real character in the escape range, is written byte by byte
                if (length <= 0)
                    length = 1;
                for (var k = 0; k < length; k++)
                    sb.Append((char)(EscapeBase + raw[i + k]));
            }
            i += length;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Returns the bytes of a name given in text form
    /// </summary>
    /// <param name="text">The text form</param>
    /// <returns>The bytes of the name</returns>
    public static byte[] Decode(string text)
    {
        var result = new List<byte>(text.Length);
        Span<byte> buffer = stackalloc byte[4];
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c >= FirstEscape && c <= LastEscape)
            {
                result.Add((byte)(c - EscapeBase));
                continue;
            }

            int count;
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                count = new Rune(c, text[i + 1]).EncodeToUtf8(buffer);
                i++;
            }
            else if (char.IsSurrogate(c))
            {
                // An unpaired surrogate has no UTF-8 form; write it as .NET would
                count = Rune.ReplacementChar.EncodeToUtf8(buffer);
            }
            else
                count = new Rune(c).EncodeToUtf8(buffer);

            for (var k = 0; k < count; k++)
                result.Add(buffer[k]);
        }
        return result.ToArray();
    }

    /// <summary>
    /// Returns the text form of a name as it was written before names were encoded: the text of a
    /// name that holds characters in U+EF80 to U+EFFF is encoded again, so those characters keep
    /// their meaning. Other names are returned unchanged.
    /// </summary>
    /// <param name="text">The name as an older version wrote it</param>
    /// <returns>The text form</returns>
    public static string FromLegacy(string text)
        => HasEscapes(text) ? Encode(Encoding.UTF8.GetBytes(text)) : text;

    /// <summary>
    /// Returns the path in the form Mono.Unix uses, where a byte that is not valid UTF-8 is
    /// written as U+0000 followed by the byte. A path without escapes is returned unchanged.
    /// </summary>
    /// <param name="path">The path in text form</param>
    /// <returns>The path for Mono.Unix</returns>
    public static string ToMonoForm(string path)
        => HasEscapes(path) ? MonoEncoding.GetString(Decode(path)) : path;

    /// <summary>
    /// Returns the path to give Mono.Unix: on Linux and macOS the form of <see cref="ToMonoForm"/>, elsewhere
    /// the path unchanged, as names there are always valid Unicode
    /// </summary>
    /// <param name="path">The path in text form</param>
    /// <returns>The path for Mono.Unix</returns>
    public static string ToUnix(string path)
        => IsInUse ? ToMonoForm(path) : path;

    /// <summary>
    /// Returns the text form of a path or name that Mono.Unix gave
    /// </summary>
    /// <param name="unixPath">The path from Mono.Unix</param>
    /// <returns>The path in text form</returns>
    public static string FromUnix(string unixPath)
        => unixPath.IndexOf('\0') >= 0 || HasEscapes(unixPath) ? Encode(MonoEncoding.GetBytes(unixPath)) : unixPath;

    /// <summary>
    /// Returns <c>true</c> if a name listed by .NET may have lost bytes, or holds a character
    /// that needs to be encoded, so the folder must be listed again with the raw names
    /// </summary>
    /// <param name="name">The name as .NET listed it</param>
    /// <returns><c>true</c> if the name needs the raw listing</returns>
    public static bool NeedsRawListing(ReadOnlySpan<char> name)
        => name.IndexOf('\uFFFD') >= 0 || name.IndexOfAnyInRange(FirstEscape, LastEscape) >= 0;

    /// <summary>
    /// Returns the length of the valid UTF-8 sequence at the start of the bytes, or 0 if the
    /// first byte does not start one
    /// </summary>
    /// <param name="bytes">The bytes</param>
    /// <param name="scalar">The character that the sequence encodes</param>
    /// <returns>The length of the sequence, or 0</returns>
    private static int ValidSequenceLength(ReadOnlySpan<byte> bytes, out int scalar)
    {
        var status = Rune.DecodeFromUtf8(bytes, out var rune, out var consumed);
        scalar = rune.Value;
        return status == System.Buffers.OperationStatus.Done ? consumed : 0;
    }
}
