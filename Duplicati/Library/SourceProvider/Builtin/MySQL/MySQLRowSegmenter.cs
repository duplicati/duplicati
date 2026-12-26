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

namespace Duplicati.Library.SourceProvider.Builtin.MySQL;

/// <summary>
/// Writes the rows of a table as INSERT statements, cut into segments that each start on a block
/// boundary, so the fixed size blocks of a backup match the previous backup again after a row was
/// added, changed or removed.
/// <para>
/// A segment ends after a row whose hash hits a target, once the segment holds at least one block
/// and at the latest when it holds <see cref="MaxSegmentBlocks"/> blocks. A statement never spans two
/// segments, so what a segment holds depends on its rows alone. After each segment, NUL bytes are
/// written up to the next block boundary. The dump programs write a NUL in a value escaped or in
/// hexadecimal, so dropping every NUL byte gives statements that any client can run.
/// </para>
/// </summary>
public sealed class MySQLRowSegmenter
{
    /// <summary>The name of this way of writing the rows, recorded with each table</summary>
    public const string SchemeName = "insert-row-hash-v1";
    /// <summary>The number of blocks after which a segment ends at the next row</summary>
    public const int MaxSegmentBlocks = 4;
    /// <summary>
    /// The length after which a statement ends at the next row. It is well below the largest statement
    /// a server takes by default, which is 16 MiB for MariaDB and 64 MiB for MySQL.
    /// </summary>
    public const int MaxStatementLength = 1024 * 1024;
    /// <summary>The line after the last row, which shows that the rows are complete</summary>
    public static ReadOnlySpan<byte> EndMarker => "-- end of rows\n"u8;

    private const ulong FnvOffset = 14695981039346656037;
    private const ulong FnvPrime = 1099511628211;

    /// <summary>The length of the output that is worth reading</summary>
    private const int FullLength = 64 * 1024;

    private readonly int m_blockSize;
    private byte[] m_text = new byte[FullLength * 2];
    private int m_textLength;
    private int m_textRead;
    private int m_padding;
    private long m_written;
    private long m_segmentLength;
    private long m_statementLength;
    private long m_rowLength;
    private ulong m_rowHash;

    /// <summary>
    /// Creates a segmenter
    /// </summary>
    /// <param name="blockSize">The block size of the backup</param>
    public MySQLRowSegmenter(int blockSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        m_blockSize = blockSize;
    }

    /// <summary>True when there is output to read</summary>
    public bool HasOutput => m_textRead < m_textLength || m_padding > 0;

    /// <summary>
    /// True when the output must be read before more rows are added: a segment ended, or there is
    /// enough to be worth reading
    /// </summary>
    public bool IsFull => m_padding > 0 || m_textLength >= FullLength;

    /// <summary>
    /// Reads the output
    /// </summary>
    /// <param name="output">The buffer to read into</param>
    /// <returns>The number of bytes read</returns>
    public int Read(Span<byte> output)
    {
        var count = Math.Min(m_textLength - m_textRead, output.Length);
        m_text.AsSpan(m_textRead, count).CopyTo(output);
        m_textRead += count;
        if (m_textRead < m_textLength)
            return count;

        m_textRead = m_textLength = 0;
        var padding = Math.Min(m_padding, output.Length - count);
        output.Slice(count, padding).Clear();
        m_padding -= padding;
        return count + padding;
    }

    private void Write(ReadOnlySpan<byte> data)
    {
        if (m_textLength + data.Length > m_text.Length)
            Array.Resize(ref m_text, Math.Max(m_text.Length * 2, m_textLength + data.Length));

        data.CopyTo(m_text.AsSpan(m_textLength));
        m_textLength += data.Length;
        m_written += data.Length;
        m_segmentLength += data.Length;
        m_statementLength += data.Length;
    }

    /// <summary>
    /// Starts a row
    /// </summary>
    /// <param name="insert">The statement up to and including the VALUES keyword, for a row that starts a statement</param>
    public void BeginRow(ReadOnlySpan<byte> insert)
    {
        if (m_statementLength == 0)
        {
            Write(insert);
            Write("\n"u8);
        }
        else
            Write(",\n"u8);

        m_rowHash = FnvOffset;
        m_rowLength = 0;
    }

    /// <summary>
    /// Adds a part of the values of the row
    /// </summary>
    /// <param name="data">The part</param>
    public void AddToRow(ReadOnlySpan<byte> data)
    {
        Write(data);

        var hash = m_rowHash;
        foreach (var b in data)
            hash = (hash ^ b) * FnvPrime;
        m_rowHash = hash;
        m_rowLength += data.Length;
    }

    /// <summary>
    /// Ends the row, and the segment or the statement when it is time to
    /// </summary>
    public void EndRow()
    {
        // A row of N bytes ends the segment with a chance of N in a block, so the distance
        // between the ends does not depend on how long the rows are
        var chance = (ulong)Math.Max(1, m_blockSize / Math.Max(1, m_rowLength));
        if (m_segmentLength >= m_blockSize && (m_rowHash % chance == 0 || m_segmentLength >= (long)m_blockSize * MaxSegmentBlocks))
        {
            EndStatement();
            m_segmentLength = 0;
            m_padding = (int)((m_blockSize - m_written % m_blockSize) % m_blockSize);
            m_written += m_padding;
        }
        else if (m_statementLength >= MaxStatementLength)
            EndStatement();
    }

    /// <summary>
    /// Ends the rows of the table
    /// </summary>
    public void EndTable()
    {
        if (m_statementLength > 0)
            EndStatement();
        Write(EndMarker);
    }

    private void EndStatement()
    {
        Write(";\n"u8);
        m_statementLength = 0;
    }
}
