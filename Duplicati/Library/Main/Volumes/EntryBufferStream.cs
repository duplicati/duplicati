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
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.Main.Volumes;

/// <summary>
/// Lets a compression module write to a stream that can only be written forward, such as an encrypting one.
/// A zip file is not written strictly forward: the size and checksum of an entry are written into its header
/// after its data. The bytes are kept in memory until <see cref="Commit"/> is called, and until then the
/// module can go back to them, so the archive is the same as one written directly to a file.
/// </summary>
internal sealed class EntryBufferStream : Stream
{
    /// <summary>
    /// The stream that gets the bytes that no longer change
    /// </summary>
    private readonly Stream m_target;
    /// <summary>
    /// The bytes that can still change
    /// </summary>
    private readonly MemoryStream m_pending = new();
    /// <summary>
    /// The number of bytes already passed on
    /// </summary>
    private long m_committed;
    /// <summary>
    /// True once the stream is disposed
    /// </summary>
    private bool m_disposed;

    /// <summary>
    /// Creates a new stream
    /// </summary>
    /// <param name="target">The stream to write to, which is disposed with this one</param>
    public EntryBufferStream(Stream target)
        => m_target = target;

    /// <summary>
    /// Passes on what is written so far, which cannot be changed afterwards
    /// </summary>
    public void Commit()
    {
        ObjectDisposedException.ThrowIf(m_disposed, this);
        m_pending.WriteTo(m_target);
        m_committed += m_pending.Length;
        m_pending.SetLength(0);
    }

    /// <inheritdoc/>
    public override bool CanRead => false;
    /// <inheritdoc/>
    public override bool CanSeek => !m_disposed;
    /// <inheritdoc/>
    public override bool CanWrite => !m_disposed;
    /// <inheritdoc/>
    public override long Length => m_committed + m_pending.Length;

    /// <inheritdoc/>
    public override long Position
    {
        get => m_committed + m_pending.Position;
        set
        {
            if (value < m_committed)
                throw new IOException($"Cannot go back to position {value}, as the first {m_committed} bytes are already written");
            m_pending.Position = value - m_committed;
        }
    }

    /// <inheritdoc/>
    public override long Seek(long offset, SeekOrigin origin)
        => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

    /// <inheritdoc/>
    public override void SetLength(long value)
        => throw new NotSupportedException();
    /// <inheritdoc/>
    public override int Read(byte[] buffer, int offset, int count)
        => throw new NotSupportedException();

    /// <inheritdoc/>
    public override void Write(byte[] buffer, int offset, int count)
        => m_pending.Write(buffer, offset, count);
    /// <inheritdoc/>
    public override void Write(ReadOnlySpan<byte> buffer)
        => m_pending.Write(buffer);
    /// <inheritdoc/>
    public override void WriteByte(byte value)
        => m_pending.WriteByte(value);
    /// <inheritdoc/>
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => m_pending.WriteAsync(buffer, offset, count, cancellationToken);
    /// <inheritdoc/>
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => m_pending.WriteAsync(buffer, cancellationToken);

    /// <summary>
    /// Does nothing, as the bytes can still change
    /// </summary>
    public override void Flush()
    {
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing && !m_disposed)
        {
            try
            {
                Commit();
            }
            finally
            {
                m_disposed = true;
                m_target.Dispose();
                m_pending.Dispose();
            }
        }

        base.Dispose(disposing);
    }
}
