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

using System.Buffers;
using Duplicati.Library.SourceProvider.Builtin.PostgreSQL;

namespace Duplicati.Library.SourceProvider.Builtin.MySQL;

/// <summary>
/// Takes the padding out of the rows of a table as they were stored, and finds their end
/// </summary>
public sealed class MySQLRowFilter
{
    private readonly string m_table;
    private bool m_atLineStart = true;
    /// <summary>How much of the end marker has passed</summary>
    private int m_markerLength;

    /// <summary>True when the end marker has passed</summary>
    public bool EndSeen => m_markerLength == MySQLRowSegmenter.EndMarker.Length;

    /// <summary>
    /// Creates the filter
    /// </summary>
    /// <param name="table">The table, for messages</param>
    public MySQLRowFilter(string table)
    {
        m_table = table;
    }

    /// <summary>
    /// Copies the statements without the padding, up to the end marker
    /// </summary>
    /// <param name="input">The stored data</param>
    /// <param name="output">Where the statements go; at least as long as the input</param>
    /// <returns>The number of bytes to pass on</returns>
    public int Filter(ReadOnlySpan<byte> input, Span<byte> output)
    {
        var marker = MySQLRowSegmenter.EndMarker;
        var length = 0;
        foreach (var b in input)
        {
            if (b == 0)
                continue;

            // Every other line starts with a parenthesis, a semicolon or the name of the statement
            if (m_markerLength > 0 || (m_atLineStart && b == marker[0]))
            {
                if (m_markerLength == marker.Length || b != marker[m_markerLength])
                    throw new IOException(Strings.MySQLRestoreProvider.UnexpectedRows(m_table));
                m_markerLength++;
                continue;
            }

            output[length++] = b;
            m_atLineStart = b == '\n';
        }

        return length;
    }
}

/// <summary>
/// Loads the rows of one table: what is written goes to a client that runs the statements inside a
/// transaction, without the padding between the segments. The transaction is committed when the end
/// marker of the rows has arrived. If the stream is closed before that, the client is stopped and the
/// server rolls the transaction back.
/// </summary>
internal sealed class MySQLTableStream : PostgreSQLRestoreStream
{
    /// <summary>The statement that ends the transaction of a table that loaded</summary>
    private static readonly byte[] Commit = "COMMIT;\n"u8.ToArray();

    private readonly MySQLClientTools.IRunningProgram m_client;
    private readonly MySQLRowFilter m_filter;
    private readonly string m_table;
    private readonly Action m_loaded;
    private readonly Action<string> m_incomplete;
    private bool m_committed;
    /// <summary>True when the failure of the load was already reported to the restore engine</summary>
    private bool m_failed;

    /// <summary>
    /// Creates the stream
    /// </summary>
    /// <param name="client">A client that runs the statements it is sent</param>
    /// <param name="table">The table, for messages</param>
    /// <param name="loaded">Called when the rows are committed</param>
    /// <param name="incomplete">Called when the stream is closed before the rows were committed, and no write reported why</param>
    public MySQLTableStream(MySQLClientTools.IRunningProgram client, string table, Action loaded, Action<string> incomplete)
    {
        m_client = client;
        m_table = table;
        m_filter = new MySQLRowFilter(table);
        m_loaded = loaded;
        m_incomplete = incomplete;
    }

    /// <inheritdoc />
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        m_written += buffer.Length;

        var output = ArrayPool<byte>.Shared.Rent(buffer.Length);
        try
        {
            int length;
            try
            {
                length = m_filter.Filter(buffer.Span, output);
            }
            catch (IOException)
            {
                m_failed = true;
                throw;
            }

            if (length > 0)
                await SendAsync(output.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
        }

        if (m_filter.EndSeen && !m_committed)
            await CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends statements to the client
    /// </summary>
    /// <param name="data">The statements</param>
    /// <param name="cancellationToken">The cancellation token</param>
    public async Task SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        try
        {
            await m_client.Input.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            await m_client.Input.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The client ended, which it does on the first error; what it wrote says why
            m_failed = true;
            var (exitCode, errorOutput) = await m_client.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            throw new IOException(Strings.MySQLSourceProvider.ToolFailed(m_client.Name, exitCode, errorOutput));
        }
    }

    private async Task CommitAsync(CancellationToken cancellationToken)
    {
        await SendAsync(Commit, cancellationToken).ConfigureAwait(false);
        try
        {
            m_client.Input.Close();
        }
        catch (IOException)
        {
            // The exit code tells
        }

        var (exitCode, errorOutput) = await m_client.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        if (exitCode != 0)
        {
            m_failed = true;
            throw new IOException(Strings.MySQLSourceProvider.ToolFailed(m_client.Name, exitCode, errorOutput));
        }

        m_committed = true;
        m_loaded();
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        // Stopping a client that has not committed makes the server roll the transaction back
        if (disposing)
        {
            m_client.Dispose();

            // Rows that ended before their end marker were not loaded, which nothing else reports
            if (!m_committed && !m_failed)
            {
                m_failed = true;
                m_incomplete(Strings.MySQLRestoreProvider.TableIncomplete(m_table));
            }
        }

        base.Dispose(disposing);
    }
}
