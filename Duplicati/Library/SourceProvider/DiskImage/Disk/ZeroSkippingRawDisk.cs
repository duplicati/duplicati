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
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.General;

namespace Duplicati.Library.SourceProvider.DiskImage.Disk;

/// <summary>
/// Wraps a physical target disk and skips all-zero writes to regions that already read as zero.
/// </summary>
/// <remarks>
/// A full disk restore writes every block, including the all-zero blocks of
/// unused space. On a new, trimmed or thinly provisioned disk those regions
/// already read as zero, and reading them is usually much cheaper than writing
/// them: a thin virtual disk does not have to allocate them, and an SSD does not
/// have to program them. A region that does not read as zero is written as
/// before, so the result is the same as writing every block.
/// </remarks>
internal sealed class ZeroSkippingRawDisk : IRawDisk
{
    /// <summary>
    /// The size of the chunks used when checking whether a region of the disk is all zero.
    /// </summary>
    private const int ZeroCheckChunkSize = 1024 * 1024;

    /// <summary>
    /// The disk the data is written to.
    /// </summary>
    private readonly IRawDisk m_disk;

    /// <summary>
    /// The number of bytes that were not written because the region already read as zero.
    /// </summary>
    private long m_skippedBytes;

    /// <summary>
    /// Initializes a new instance of the <see cref="ZeroSkippingRawDisk"/> class.
    /// </summary>
    /// <param name="disk">The disk to write to. It is disposed with this instance.</param>
    public ZeroSkippingRawDisk(IRawDisk disk)
    {
        m_disk = disk ?? throw new ArgumentNullException(nameof(disk));
    }

    /// <summary>
    /// Gets the number of bytes that were not written because the region already read as zero.
    /// </summary>
    public long SkippedBytes => Interlocked.Read(ref m_skippedBytes);

    /// <inheritdoc />
    public static string Prefix => string.Empty;

    /// <inheritdoc />
    public string DevicePath => m_disk.DevicePath;

    /// <inheritdoc />
    public long Size => m_disk.Size;

    /// <inheritdoc />
    public int SectorSize => m_disk.SectorSize;

    /// <inheritdoc />
    public long Sectors => m_disk.Sectors;

    /// <inheritdoc />
    public bool IsWriteable => m_disk.IsWriteable;

    /// <inheritdoc />
    public Task<bool> AutoUnmountAsync(CancellationToken cancellationToken)
        => m_disk.AutoUnmountAsync(cancellationToken);

    /// <inheritdoc />
    public Task<string?> InitializeAsync(CancellationToken cancellationToken)
        => m_disk.InitializeAsync(cancellationToken);

    /// <inheritdoc />
    public Task<string?> InitializeAsync(bool enableWrite, CancellationToken cancellationToken)
        => m_disk.InitializeAsync(enableWrite, cancellationToken);

    /// <inheritdoc />
    public Task<bool> FinalizeAsync(CancellationToken cancellationToken)
        => m_disk.FinalizeAsync(cancellationToken);

    /// <inheritdoc />
    public Task<Stream> ReadSectorsAsync(long startSector, int sectorCount, CancellationToken cancellationToken)
        => m_disk.ReadSectorsAsync(startSector, sectorCount, cancellationToken);

    /// <inheritdoc />
    public Task<Stream> ReadBytesAsync(long offset, int length, CancellationToken cancellationToken)
        => m_disk.ReadBytesAsync(offset, length, cancellationToken);

    /// <inheritdoc />
    public Task<int> ReadBytesAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        => m_disk.ReadBytesAsync(offset, destination, cancellationToken);

    /// <inheritdoc />
    public Task<int> WriteSectorsAsync(long startSector, byte[] data, CancellationToken cancellationToken)
        => WriteBytesAsync(startSector * SectorSize, data.AsMemory(), cancellationToken);

    /// <inheritdoc />
    public Task<int> WriteBytesAsync(long offset, byte[] data, CancellationToken cancellationToken)
        => WriteBytesAsync(offset, data.AsMemory(), cancellationToken);

    /// <inheritdoc />
    public async Task<int> WriteBytesAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        // Writes the disk would reject are passed on, so it reports them as before
        if (data.Length > 0 && IsWriteable && offset >= 0 && offset + data.Length <= Size
            && !data.Span.ContainsAnyExcept((byte)0)
            && await IsRegionZeroAsync(offset, data.Length, cancellationToken).ConfigureAwait(false))
        {
            Interlocked.Add(ref m_skippedBytes, data.Length);
            return data.Length;
        }

        return await m_disk.WriteBytesAsync(offset, data, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks whether a region of the disk reads as all zero.
    /// </summary>
    /// <param name="offset">The offset of the region.</param>
    /// <param name="length">The length of the region.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><c>true</c> if every byte in the region is zero.</returns>
    private async Task<bool> IsRegionZeroAsync(long offset, int length, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(length, ZeroCheckChunkSize));
        try
        {
            var position = 0;
            while (position < length)
            {
                var chunk = buffer.AsMemory(0, Math.Min(buffer.Length, length - position));
                var read = await m_disk.ReadBytesAsync(offset + position, chunk, cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                    return false;
                if (chunk.Span[..read].ContainsAnyExcept((byte)0))
                    return false;
                position += read;
            }

            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    public static async IAsyncEnumerable<PhysicalDriveInfo> ListPhysicalDrivesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // The wrapper is not a drive of its own
        await Task.CompletedTask.ConfigureAwait(false);
        yield break;
    }

    /// <inheritdoc />
    public void Dispose()
        => m_disk.Dispose();
}
