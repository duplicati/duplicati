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
using Duplicati.Library.Interface;

namespace Duplicati.Library.SourceProvider.Builtin.MySQL;

/// <summary>
/// One run of the dump program, read forward as a stream. It holds the rows of every table, one
/// statement on each line, table after table in the order of the statements that create them.
/// The rows of a table that is asked for after others that nobody read make those be discarded.
/// </summary>
public sealed class MySQLDumpSession : IDisposable
{
    /// <summary>What the statement of a row starts with, up to the quote of the table name</summary>
    private static ReadOnlySpan<byte> InsertStart => "INSERT INTO `"u8;
    /// <summary>What is between the columns and the values in the statement of a row</summary>
    private static ReadOnlySpan<byte> ValuesKeyword => " VALUES "u8;

    /// <summary>
    /// What the other lines of the dump start with: the settings of the session, and the transactions
    /// MariaDB puts around the rows. Any other line is something this does not know how to restore.
    /// </summary>
    private static readonly string[] KnownLines = ["/*", "--", "SET ", "set ", "COMMIT", "commit"];

    /// <summary>A quoted name in the statement of a row: first that of the table, then those of the columns</summary>
    private static readonly Regex QuotedName = new("`(?:[^`]|``)*`", RegexOptions.CultureInvariant);

    private const int ReadSize = 128 * 1024;

    private readonly MySQLClientTools.IRunningProgram m_program;
    /// <summary>The place in the order of the dump of each table, and its columns when the dump started</summary>
    private readonly Dictionary<string, (int Index, HashSet<string> Columns)> m_tables;
    /// <summary>The tables whose rows do not fit the statements that create the tables, and why</summary>
    private readonly Dictionary<string, string> m_changedTables = new(StringComparer.Ordinal);
    private readonly HashSet<string> m_opened = new(StringComparer.Ordinal);

    private byte[] m_buffer = new byte[ReadSize * 2];
    private int m_start;
    private int m_end;
    private bool m_outputEnded;

    /// <summary>The table the row at the read position belongs to, or null when no row was reached</summary>
    private string? m_rowTable;
    /// <summary>The statement of the row at the read position, up to and including the VALUES keyword</summary>
    private byte[] m_insert = [];
    /// <summary>The table <see cref="m_insert"/> names</summary>
    private string? m_insertTable;
    /// <summary>The place in the order of the tables of the last one that had rows</summary>
    private int m_lastTableIndex = -1;
    /// <summary>True when a part of the values of the row was passed on</summary>
    private bool m_inRow;
    private bool m_ended;
    private Exception? m_failure;
    /// <summary>What is added to the error of a dump that lost its connection to the server, or null</summary>
    private readonly string? m_lostConnectionHint;

    private MySQLDumpSession(MySQLClientTools.IRunningProgram program, IEnumerable<(string Name, IEnumerable<string> Columns)> tables, string? lostConnectionHint)
    {
        m_program = program;
        m_lostConnectionHint = lostConnectionHint;
        m_tables = tables
            .Select((table, index) => (table, index))
            .ToDictionary(x => x.table.Name, x => (x.index, x.table.Columns.ToHashSet(StringComparer.OrdinalIgnoreCase)), StringComparer.Ordinal);
    }

    /// <summary>
    /// Starts to read a dump, up to the first row. When this returns the program has taken its
    /// snapshot of the database.
    /// </summary>
    /// <param name="program">The started dump program</param>
    /// <param name="tables">The tables, in the order of the dump, with their columns</param>
    /// <param name="lostConnectionHint">What is added to the error of a dump that lost its connection to the server, or null</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The session</returns>
    public static async Task<MySQLDumpSession> StartAsync(MySQLClientTools.IRunningProgram program, IEnumerable<(string Name, IEnumerable<string> Columns)> tables, string? lostConnectionHint, CancellationToken cancellationToken)
    {
        var session = new MySQLDumpSession(program, tables, lostConnectionHint);
        try
        {
            await session.MoveToRowAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch (IOException ex)
        {
            session.Dispose();
            throw new UserInformationException(ex.Message, MySQLEventIds.ToolFailed, ex);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Marks a table as opened; each can be opened once
    /// </summary>
    /// <param name="table">The table name</param>
    /// <returns>False if the table was opened before</returns>
    public bool TryOpen(string table)
        => m_opened.Add(table);

    /// <summary>
    /// Adds rows of a table to a segmenter, until it holds enough to be read
    /// </summary>
    /// <param name="table">The table name</param>
    /// <param name="segmenter">The segmenter of the table</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>False when the last row was added</returns>
    public async ValueTask<bool> ReadRowsAsync(string table, MySQLRowSegmenter segmenter, CancellationToken cancellationToken)
    {
        if (m_failure != null)
            throw new IOException(m_failure.Message, m_failure);

        try
        {
            var index = m_tables[table].Index;

            // The rest of a row whose reader stopped before its end
            if (m_inRow && m_rowTable != table)
                await PassRowAsync(null, cancellationToken).ConfigureAwait(false);

            while (!segmenter.IsFull)
            {
                if (!m_inRow)
                {
                    await MoveToRowAsync(cancellationToken).ConfigureAwait(false);
                    if (m_rowTable == null)
                        return false;

                    // A table that was created after the tables were listed is not in the backup
                    var rowIndex = m_tables.TryGetValue(m_rowTable, out var rowTable) ? rowTable.Index : -1;
                    if (rowIndex > index)
                        return false;

                    if (rowIndex < index)
                    {
                        await PassRowAsync(null, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    // Only this table fails, as the rest of the dump is not affected
                    if (m_changedTables.TryGetValue(table, out var changed))
                        throw new IOException(changed);

                    segmenter.BeginRow(m_insert);
                }

                await PassRowAsync(segmenter, cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (IOException ex) when (!m_changedTables.ContainsKey(table))
        {
            // Every later read fails with the same error, so each table after the failure is
            // reported, and none is taken to be empty
            m_failure = new IOException(Strings.MySQLSourceProvider.DumpEndedEarly(ex.Message), ex);
            throw m_failure;
        }
    }

    /// <summary>
    /// Moves to the values of the next row, unless the read position is at one
    /// </summary>
    private async Task MoveToRowAsync(CancellationToken cancellationToken)
    {
        while (m_rowTable == null && !m_ended)
        {
            if (!await EnsureAsync(InsertStart.Length, cancellationToken).ConfigureAwait(false) && m_start == m_end)
            {
                // The rows are only complete when the program ended well
                m_ended = true;
                var (exitCode, errorOutput) = await m_program.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                if (exitCode != 0)
                    throw new IOException(FailureMessage(exitCode, errorOutput));
                return;
            }

            if (Available.StartsWith(InsertStart))
                await ReadInsertAsync(cancellationToken).ConfigureAwait(false);
            else
                await SkipLineAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private ReadOnlySpan<byte> Available => m_buffer.AsSpan(m_start, m_end - m_start);

    /// <summary>
    /// Reads the statement of a row up to its values
    /// </summary>
    private async Task ReadInsertAsync(CancellationToken cancellationToken)
    {
        // The rows of a table all have the same start
        if (m_insert.Length > 0 && await EnsureAsync(m_insert.Length + 1, cancellationToken).ConfigureAwait(false)
            && Available.StartsWith(m_insert) && m_buffer[m_start + m_insert.Length] == ' ')
        {
            m_start += m_insert.Length + 1;
            m_rowTable = m_insertTable;
            return;
        }

        int length;
        while ((length = FindValues(Available)) < 0)
            if (!await EnsureAsync(m_end - m_start + 1, cancellationToken).ConfigureAwait(false))
                throw await EndedInsideRowAsync(cancellationToken).ConfigureAwait(false);

        m_insert = Available[..(length - 1)].ToArray();
        m_start += length;

        var names = QuotedName.Matches(Encoding.UTF8.GetString(m_insert)).Select(x => MySQLText.UnquoteIdentifier(x.Value)).ToList();
        m_rowTable = m_insertTable = names[0];
        if (!m_tables.TryGetValue(m_rowTable, out var table))
            return;

        // A table is only taken to have no rows because a later table was reached, so the order must hold
        if (table.Index < m_lastTableIndex)
            throw new IOException(Strings.MySQLSourceProvider.UnexpectedDump(m_rowTable));
        m_lastTableIndex = table.Index;

        // A server can add or rename a column without the dump noticing. The rows could then not be loaded
        // into the table the backup creates. A column that is missing gets its default value.
        if (names.Skip(1).FirstOrDefault(x => !table.Columns.Contains(x)) is { } added)
            m_changedTables[m_rowTable] = Strings.MySQLSourceProvider.TableChanged(m_rowTable, added);
    }

    /// <summary>
    /// Finds where the values of a row start, which is after the first VALUES keyword outside the quoted names
    /// </summary>
    /// <returns>The position of the values, or a negative number when more of the statement is needed</returns>
    private static int FindValues(ReadOnlySpan<byte> statement)
    {
        var quoted = false;
        for (var i = 0; i < statement.Length; i++)
        {
            // A quote in a name is written twice, which leaves the name and enters it again
            if (statement[i] == '`')
                quoted = !quoted;
            else if (!quoted && statement[i] == ' ' && statement[i..].StartsWith(ValuesKeyword))
                return i + ValuesKeyword.Length;
        }

        return -1;
    }

    /// <summary>
    /// Passes on a part of the values of a row, or discards all of the row
    /// </summary>
    /// <param name="segmenter">What the values are added to, or null to discard them</param>
    /// <param name="cancellationToken">The cancellation token</param>
    private async Task PassRowAsync(MySQLRowSegmenter? segmenter, CancellationToken cancellationToken)
    {
        m_inRow = true;
        do
        {
            // A line break in a value is written escaped, so this one ends the row
            var length = Available.IndexOf((byte)'\n');
            if (length >= 0)
            {
                var row = Available[..length];
                if (row.EndsWith("\r"u8))
                    row = row[..^1];
                if (!row.EndsWith(";"u8))
                    throw new IOException(Strings.MySQLSourceProvider.UnexpectedDump(m_rowTable!));

                segmenter?.AddToRow(row[..^1]);
                segmenter?.EndRow();
                m_start += length + 1;
                m_inRow = false;
                m_rowTable = null;
                return;
            }

            // What may be the end of the row is kept until the line break
            var part = m_end - m_start - 2;
            if (part > 0)
            {
                segmenter?.AddToRow(Available[..part]);
                m_start += part;
                if (segmenter != null)
                    return;
            }

            if (!await EnsureAsync(m_end - m_start + 1, cancellationToken).ConfigureAwait(false))
                throw await EndedInsideRowAsync(cancellationToken).ConfigureAwait(false);
        }
        while (true);
    }

    /// <summary>
    /// Discards a line that has no row
    /// </summary>
    private async Task SkipLineAsync(CancellationToken cancellationToken)
    {
        int length;
        while ((length = Available.IndexOf((byte)'\n')) < 0)
            if (!await EnsureAsync(m_end - m_start + 1, cancellationToken).ConfigureAwait(false))
            {
                length = m_end - m_start;
                break;
            }

        var line = Encoding.UTF8.GetString(Available[..length]).Trim();
        if (line.Length > 0 && !KnownLines.Any(x => line.StartsWith(x, StringComparison.Ordinal)))
            throw new IOException(Strings.MySQLSourceProvider.UnexpectedDump(line.Length > 100 ? line.Substring(0, 100) : line));

        m_start = Math.Min(m_start + length + 1, m_end);
    }

    private async Task<IOException> EndedInsideRowAsync(CancellationToken cancellationToken)
    {
        var (exitCode, errorOutput) = await m_program.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return new IOException(FailureMessage(exitCode, errorOutput));
    }

    /// <summary>
    /// Tells whether the errors of a dump program say that the server ended the connection, which it
    /// does when nothing reads what it sends for longer than its write timeout
    /// </summary>
    /// <param name="errorOutput">What the program wrote as errors</param>
    /// <returns>True when the connection was lost</returns>
    public static bool IsLostConnection(string errorOutput)
        => errorOutput.Contains("Lost connection", StringComparison.OrdinalIgnoreCase) || errorOutput.Contains("Error 2013", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The error for a dump program that failed, with the hint when it lost its connection
    /// </summary>
    private string FailureMessage(int exitCode, string errorOutput)
    {
        var message = Strings.MySQLSourceProvider.ToolFailed(m_program.Name, exitCode, errorOutput);
        return m_lostConnectionHint != null && IsLostConnection(errorOutput) ? message + " " + m_lostConnectionHint : message;
    }

    /// <summary>
    /// Reads until a number of bytes is available
    /// </summary>
    /// <returns>False when the output ended before that</returns>
    private async ValueTask<bool> EnsureAsync(int count, CancellationToken cancellationToken)
    {
        while (m_end - m_start < count)
        {
            if (m_outputEnded)
                return false;

            if (m_buffer.Length - m_end < ReadSize)
            {
                var available = m_end - m_start;
                var target = m_buffer.Length < available + ReadSize ? new byte[Math.Max(m_buffer.Length * 2, available + ReadSize)] : m_buffer;
                Buffer.BlockCopy(m_buffer, m_start, target, 0, available);
                m_buffer = target;
                m_start = 0;
                m_end = available;
            }

            var read = await m_program.Output.ReadAsync(m_buffer.AsMemory(m_end), cancellationToken).ConfigureAwait(false);
            m_outputEnded = read == 0;
            m_end += read;
        }

        return true;
    }

    /// <inheritdoc />
    public void Dispose()
        => m_program.Dispose();
}

/// <summary>
/// The stream of the rows of a table. Its length is not known before it is read.
/// </summary>
public sealed class MySQLRowStream : Stream, IStreamedSourceStream
{
    private readonly MySQLDumpSession m_session;
    private readonly string m_table;
    private readonly MySQLRowSegmenter m_segmenter;
    private readonly string? m_openFailure;
    private bool m_tableEnded;
    private long m_position;

    /// <summary>
    /// Creates the stream
    /// </summary>
    /// <param name="session">The dump</param>
    /// <param name="table">The table</param>
    /// <param name="blockSize">The block size of the backup</param>
    /// <param name="openFailure">An error to fail the first read with, or null</param>
    public MySQLRowStream(MySQLDumpSession session, string table, int blockSize, string? openFailure)
    {
        m_session = session;
        m_table = table;
        m_segmenter = new MySQLRowSegmenter(blockSize);
        m_openFailure = openFailure;
    }

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        // The error is raised by the read, and not when the entry is opened, so the backup
        // treats it as a stream that failed and keeps the copy from the previous backup
        if (m_openFailure != null)
            throw new IOException(m_openFailure);

        if (buffer.Length == 0)
            return 0;

        if (!m_segmenter.HasOutput && !m_tableEnded && !await m_session.ReadRowsAsync(m_table, m_segmenter, cancellationToken).ConfigureAwait(false))
        {
            m_tableEnded = true;
            m_segmenter.EndTable();
        }

        var read = m_segmenter.Read(buffer.Span);
        m_position += read;
        return read;
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count)
        => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

    /// <inheritdoc />
    public override bool CanRead => true;
    /// <inheritdoc />
    public override bool CanSeek => false;
    /// <inheritdoc />
    public override bool CanWrite => false;
    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();
    /// <inheritdoc />
    public override long Position { get => m_position; set => throw new NotSupportedException(); }
    /// <inheritdoc />
    public override void Flush() { }
    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();
    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
