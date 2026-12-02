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
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Duplicati.Library.Main.Operation.Restore;

/// <summary>
/// Writes the blocks of a restored file, and leaves the blocks that only hold zeros as holes
/// when the file is written past its end, so a sparse file does not take its full size on disk
/// </summary>
internal sealed class SparseBlockWriter
{
    /// <summary>
    /// The log tag for this class
    /// </summary>
    private static readonly string LOGTAG = Logging.Log.LogTagFromType<SparseBlockWriter>();

    /// <summary>
    /// FSCTL_SET_SPARSE from winioctl.h, marks a file as sparse on NTFS and ReFS
    /// </summary>
    private const uint FSCTL_SET_SPARSE = 0x000900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle hDevice, uint dwIoControlCode, IntPtr lpInBuffer, int nInBufferSize, IntPtr lpOutBuffer, int nOutBufferSize, out int lpBytesReturned, IntPtr lpOverlapped);

    /// <summary>
    /// The stream the file is written to
    /// </summary>
    private readonly Stream m_stream;
    /// <summary>
    /// The path of the file, for the log
    /// </summary>
    private readonly string m_path;
    /// <summary>
    /// Whether blocks with only zeros may still be left as holes
    /// </summary>
    private bool m_enabled;
    /// <summary>
    /// Whether the file is marked sparse, where the platform needs that
    /// </summary>
    private bool m_marked;

    /// <summary>
    /// Creates a writer for a restored file
    /// </summary>
    /// <param name="stream">The stream the file is written to</param>
    /// <param name="path">The path of the file, for the log</param>
    /// <param name="enabled">Whether blocks with only zeros are left as holes. Only a <see cref="FileStream"/> can have holes, so other streams are always written in full</param>
    public SparseBlockWriter(Stream stream, string path, bool enabled)
    {
        m_stream = stream;
        m_path = path;
        m_enabled = enabled && stream is FileStream;
    }

    /// <summary>
    /// Gets whether a block only holds zeros
    /// </summary>
    /// <param name="data">The block</param>
    /// <returns><c>true</c> if all bytes are zero</returns>
    internal static bool IsAllZero(ReadOnlySpan<byte> data)
        => data.IndexOfAnyExcept((byte)0) < 0;

    /// <summary>
    /// Writes a block at the position of the stream. A block that only holds zeros, and is past
    /// the end of the file, is skipped instead, which leaves a hole in the file.
    /// </summary>
    /// <param name="data">The block</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>An awaitable task</returns>
    public async Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        // Only the part past the end of the file is known to read as zeros. A block inside the
        // file may hold older data, so it is always written.
        if (m_enabled && m_stream.Position >= m_stream.Length && IsAllZero(data.Span) && EnsureSparse())
        {
            m_stream.Seek(data.Length, SeekOrigin.Current);
            return;
        }

        await m_stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the length of the file, as blocks skipped at the end did not make it longer
    /// </summary>
    /// <param name="length">The length the file must have</param>
    public void Complete(long length)
    {
        if (m_marked && m_stream.Length < length)
            m_stream.SetLength(length);
    }

    /// <summary>
    /// Marks the file as sparse the first time a block is skipped. Windows fills a skipped
    /// range with zeros on disk unless the file is sparse. Other systems leave holes in files
    /// that support them, and fill them on file systems that do not, as when the zeros are written.
    /// </summary>
    /// <returns><c>true</c> if blocks can be skipped</returns>
    private bool EnsureSparse()
    {
        if (m_marked)
            return true;

        if (OperatingSystem.IsWindows() && !SetSparse(((FileStream)m_stream).SafeFileHandle))
        {
            Logging.Log.WriteVerboseMessage(LOGTAG, "SetSparseFailed", "Could not mark {0} as sparse ({1}), so its blocks with zeros are written", m_path, Marshal.GetPInvokeErrorMessage(Marshal.GetLastPInvokeError()));
            m_enabled = false;
            return false;
        }

        m_marked = true;
        return true;
    }

    /// <summary>
    /// Sends FSCTL_SET_SPARSE for the file handle
    /// </summary>
    /// <param name="handle">The file handle</param>
    /// <returns><c>true</c> if the file was marked sparse</returns>
    [SupportedOSPlatform("windows")]
    private static bool SetSparse(SafeFileHandle handle)
        => DeviceIoControl(handle, FSCTL_SET_SPARSE, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
}
