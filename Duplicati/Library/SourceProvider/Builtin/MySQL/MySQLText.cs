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

using System.Text;
using System.Text.RegularExpressions;

namespace Duplicati.Library.SourceProvider.Builtin.MySQL;

/// <summary>
/// Reads and changes the statements the dump programs write
/// </summary>
public static class MySQLText
{
    /// <summary>
    /// The start of the first line of a dump by MariaDB. It is a command to the client of MariaDB,
    /// and an error for that of MySQL.
    /// </summary>
    private static ReadOnlySpan<byte> SandboxLine => @"/*M!999999\-"u8;

    /// <summary>
    /// A statement that creates a table, with its name
    /// </summary>
    private static readonly Regex CreateTable = new(@"\G\s*CREATE TABLE (`(?:[^`]|``)*`)", RegexOptions.CultureInvariant);

    /// <summary>
    /// The user a program or a view runs as, where the dump programs write it: at the start of a line,
    /// after CREATE, on its own or in comments that are statements to the server
    /// </summary>
    private static readonly Regex Definer = new(
        @"^(CREATE |/\*!\d+ CREATE\*/ /\*!\d+ |/\*!\d+ )DEFINER=`(?:[^`]|``)*`(?:@`(?:[^`]|``)*`)? ?",
        RegexOptions.CultureInvariant | RegexOptions.Multiline);

    /// <summary>
    /// Writes a name so the server reads it as that exact identifier
    /// </summary>
    /// <param name="name">The name</param>
    /// <returns>The quoted identifier</returns>
    public static string QuoteIdentifier(string name)
        => "`" + name.Replace("`", "``") + "`";

    /// <summary>
    /// Reverses <see cref="QuoteIdentifier"/>
    /// </summary>
    /// <param name="identifier">The quoted identifier</param>
    /// <returns>The name</returns>
    public static string UnquoteIdentifier(string identifier)
        => identifier.Substring(1, identifier.Length - 2).Replace("``", "`");

    /// <summary>
    /// Writes a text so the server reads it as that exact string, whatever its SQL mode is
    /// </summary>
    /// <param name="text">The text</param>
    /// <returns>An expression with the text as its value</returns>
    public static string TextLiteral(string text)
        => "convert(x'" + Convert.ToHexString(Encoding.UTF8.GetBytes(text)) + "' using utf8mb4)";

    /// <summary>
    /// Takes out of a dump what depends on where it was made: the line only the client of MariaDB
    /// takes, and the carriage return the programs add to every line on Windows
    /// </summary>
    /// <param name="dump">What the program wrote</param>
    /// <param name="fromWindows">True when the program ran on Windows</param>
    /// <returns>The statements</returns>
    public static byte[] Normalize(byte[] dump, bool fromWindows)
    {
        var start = 0;
        if (dump.AsSpan().StartsWith(SandboxLine))
        {
            var end = Array.IndexOf(dump, (byte)'\n');
            start = end < 0 ? dump.Length : end + 1;
        }

        if (!fromWindows)
            return dump[start..];

        var output = new MemoryStream(dump.Length);
        for (var i = start; i < dump.Length; i++)
            if (dump[i] != '\r' || i + 1 == dump.Length || dump[i + 1] != '\n')
                output.WriteByte(dump[i]);
        return output.ToArray();
    }

    /// <summary>
    /// Finds the statements that create the tables, in the order the dump has them
    /// </summary>
    /// <param name="definitions">The statements that create the tables, as they were dumped</param>
    /// <returns>The name and the statement of each table</returns>
    public static IReadOnlyList<(string Table, string Statement)> ParseTables(byte[] definitions)
    {
        var text = Encoding.UTF8.GetString(definitions);
        var tables = new List<(string, string)>();
        var position = 0;
        while (position < text.Length)
        {
            var end = StatementEnd(text, position);
            var match = CreateTable.Match(text, position, end - position);
            if (match.Success)
                tables.Add((UnquoteIdentifier(match.Groups[1].Value), text.Substring(position, end - position).Trim()));
            position = end;
        }

        return tables;
    }

    /// <summary>
    /// Finds the end of a statement: past the first semicolon that is outside quotes
    /// </summary>
    private static int StatementEnd(string text, int position)
    {
        while (position < text.Length)
        {
            var c = text[position++];
            if (c == ';')
                return position;
            if (c is '\'' or '"' or '`')
            {
                // A quote that is written twice ends the text and starts it again, which comes to the same
                while (position < text.Length && text[position] != c)
                    position += text[position] == '\\' && c != '`' ? 2 : 1;
                position++;
            }
        }

        return text.Length;
    }

    /// <summary>
    /// Takes out the user the programs and views run as, so they are created with the user that restores
    /// </summary>
    /// <param name="statements">The statements</param>
    /// <returns>The statements without definers</returns>
    public static byte[] RemoveDefiners(byte[] statements)
        // One character for each byte, so what is not matched is passed on unchanged
        => Encoding.Latin1.GetBytes(Definer.Replace(Encoding.Latin1.GetString(statements), "$1"));
}
