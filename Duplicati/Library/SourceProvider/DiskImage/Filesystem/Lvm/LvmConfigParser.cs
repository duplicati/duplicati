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
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Lvm;

/// <summary>
/// Parses the text format of the LVM metadata. A section becomes a dictionary, an array a list,
/// a number a <see cref="long"/> and a text a <see cref="string"/>.
/// </summary>
internal sealed class LvmConfigParser
{
    /// <summary>
    /// The number of sections that can be inside each other. LVM uses four.
    /// </summary>
    private const int MaxDepth = 16;

    private readonly string m_text;
    private int m_position;

    private LvmConfigParser(string text) => m_text = text;

    /// <summary>
    /// Parses the metadata.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The top level section.</returns>
    /// <exception cref="InvalidDataException">The text is not valid.</exception>
    public static Dictionary<string, object> Parse(string text) => new LvmConfigParser(text).ReadSection(0);

    private Dictionary<string, object> ReadSection(int depth)
    {
        if (depth > MaxDepth)
            throw Invalid();

        var section = new Dictionary<string, object>();
        while (true)
        {
            var next = Peek();
            if (next == '\0' && depth == 0)
                return section;
            if (next == '}' && depth > 0)
            {
                m_position++;
                return section;
            }

            var name = ReadName();
            object value;
            if (Peek() == '{')
            {
                m_position++;
                value = ReadSection(depth + 1);
            }
            else
            {
                Expect('=');
                value = ReadValue();
            }

            if (!section.TryAdd(name, value))
                throw Invalid();
        }
    }

    private object ReadValue()
    {
        if (Peek() != '[')
            return ReadScalar();

        m_position++;
        var values = new List<object>();
        while (Peek() != ']')
        {
            values.Add(ReadScalar());
            if (Peek() != ']')
                Expect(',');
        }
        m_position++;
        return values;
    }

    private object ReadScalar()
    {
        if (Peek() == '"')
        {
            var text = new StringBuilder();
            for (m_position++; m_position < m_text.Length && m_text[m_position] != '"'; m_position++)
            {
                if (m_text[m_position] == '\\')
                    m_position++;
                if (m_position < m_text.Length)
                    text.Append(m_text[m_position]);
            }
            Expect('"');
            return text.ToString();
        }

        var start = m_position;
        while (m_position < m_text.Length && (char.IsAsciiLetterOrDigit(m_text[m_position]) || m_text[m_position] is '-' or '+' or '.'))
            m_position++;
        return long.TryParse(m_text.AsSpan(start, m_position - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw Invalid();
    }

    private string ReadName()
    {
        Peek();
        var start = m_position;
        while (m_position < m_text.Length && (char.IsAsciiLetterOrDigit(m_text[m_position]) || m_text[m_position] is '-' or '+' or '.' or '_' or '/'))
            m_position++;
        return m_position > start ? m_text[start..m_position] : throw Invalid();
    }

    private void Expect(char expected)
    {
        if (Peek() != expected)
            throw Invalid();
        m_position++;
    }

    /// <summary>
    /// Returns the next character that is not white space or part of a comment, or zero at the end.
    /// </summary>
    private char Peek()
    {
        for (; m_position < m_text.Length; m_position++)
        {
            var c = m_text[m_position];
            if (c == '#')
            {
                var end = m_text.IndexOf('\n', m_position);
                m_position = end < 0 ? m_text.Length - 1 : end;
            }
            else if (!char.IsWhiteSpace(c) && c != '\0')
                return c;
        }
        return '\0';
    }

    private InvalidDataException Invalid() => new($"The LVM metadata is not valid at position {m_position}.");
}
