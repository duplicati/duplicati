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
using System.IO;

namespace Duplicati.Library.Encryption;

/// <summary>
/// Passes data on to an AES encrypting stream in whole blocks, and what is left of the last block when it is disposed.
/// SharpAESCrypt keeps the end of a write that is not a whole number of blocks, and the writes after it, in a buffer.
/// For the file formats before version 3 it drops that buffer without an error if it holds a whole number of blocks
/// when the stream is closed. With only whole blocks written before the last write, the buffer is never used that way.
/// </summary>
internal sealed class WholeBlockStream : Stream
{
    /// <summary>
    /// The size of an AES block
    /// </summary>
    private const int BLOCK_SIZE = 16;
    /// <summary>
    /// The encrypting stream
    /// </summary>
    private readonly Stream m_target;
    /// <summary>
    /// The start of a block that is not complete
    /// </summary>
    private readonly byte[] m_block = new byte[BLOCK_SIZE];
    /// <summary>
    /// The number of bytes in <see cref="m_block"/>, which is always less than a block between writes
    /// </summary>
    private int m_blockLength;
    /// <summary>
    /// True once the stream is disposed
    /// </summary>
    private bool m_disposed;

    /// <summary>
    /// Creates a new stream
    /// </summary>
    /// <param name="target">The encrypting stream, which is disposed with this one</param>
    public WholeBlockStream(Stream target)
        => m_target = target;

    /// <inheritdoc/>
    public override bool CanRead => false;
    /// <inheritdoc/>
    public override bool CanSeek => false;
    /// <inheritdoc/>
    public override bool CanWrite => !m_disposed;
    /// <inheritdoc/>
    public override long Length => m_target.Length;
    /// <inheritdoc/>
    public override long Position
    {
        get => m_target.Position;
        set => throw new NotSupportedException();
    }

    /// <inheritdoc/>
    public override void Flush()
    {
    }

    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    /// <inheritdoc/>
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count)
    {
        ObjectDisposedException.ThrowIf(m_disposed, this);

        if (m_blockLength > 0)
        {
            var missing = Math.Min(BLOCK_SIZE - m_blockLength, count);
            Array.Copy(buffer, offset, m_block, m_blockLength, missing);
            m_blockLength += missing;
            offset += missing;
            count -= missing;

            if (m_blockLength < BLOCK_SIZE)
                return;

            m_target.Write(m_block, 0, BLOCK_SIZE);
            m_blockLength = 0;
        }

        var rest = count % BLOCK_SIZE;
        if (count > rest)
            m_target.Write(buffer, offset, count - rest);

        Array.Copy(buffer, offset + count - rest, m_block, 0, rest);
        m_blockLength = rest;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !m_disposed)
        {
            m_disposed = true;
            try
            {
                if (m_blockLength > 0)
                    m_target.Write(m_block, 0, m_blockLength);
            }
            finally
            {
                m_target.Dispose();
            }
        }

        base.Dispose(disposing);
    }
}
