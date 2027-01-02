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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem;

/// <summary>
/// A range of a backed up partition, in bytes.
/// </summary>
/// <param name="Offset">The offset in the partition.</param>
/// <param name="Length">The length.</param>
public readonly record struct PartitionRange(long Offset, long Length);

/// <summary>
/// Gives access to parts of a backed up partition as if they were a partition of their own.
/// The parts do not need to start at a block boundary: a block is put together
/// from the blocks of the partition that hold it.
/// </summary>
/// <param name="source">Reads the blocks of the partition.</param>
/// <param name="blockSize">The block size the partition was backed up with, which is also the block size of the result.</param>
/// <param name="ranges">The parts of the partition, in the order of the content.</param>
public sealed class PartitionSliceBlockSource(IImageBlockSource source, int blockSize, IReadOnlyList<PartitionRange> ranges) : IImageBlockSource
{
    private readonly long m_size = ranges.Sum(x => x.Length);

    /// <inheritdoc />
    public Task FetchAsync(IReadOnlyCollection<long> blockAddresses, CancellationToken cancellationToken)
    {
        var addresses = new SortedSet<long>();
        foreach (var address in blockAddresses)
            foreach (var piece in GetPieces(address))
                addresses.Add(piece.SourceBlock);
        return source.FetchAsync(addresses, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<byte[]?> ReadBlockAsync(long blockAddress, CancellationToken cancellationToken)
    {
        byte[]? result = null;
        byte[]? data = null;
        var dataAddress = -1L;
        foreach (var piece in GetPieces(blockAddress))
        {
            // Small ranges can be in the same block
            if (piece.SourceBlock != dataAddress)
            {
                data = await source.ReadBlockAsync(piece.SourceBlock, cancellationToken).ConfigureAwait(false);
                dataAddress = piece.SourceBlock;
            }
            if (data == null)
                continue;

            result ??= new byte[Math.Min(blockSize, m_size - blockAddress)];
            var length = Math.Min(piece.Length, data.Length - piece.SourceOffset);
            if (length > 0)
                Array.Copy(data, piece.SourceOffset, result, piece.Position, length);
        }

        return result;
    }

    /// <inheritdoc />
    public void Release() => source.Release();

    /// <summary>
    /// Finds the pieces that a block is made of. Each is in one block of the partition.
    /// </summary>
    private IEnumerable<(long SourceBlock, int SourceOffset, int Position, int Length)> GetPieces(long blockAddress)
    {
        var rangeStart = 0L;
        foreach (var range in ranges)
        {
            var end = Math.Min(blockAddress + blockSize, rangeStart + range.Length);
            for (var position = Math.Max(blockAddress, rangeStart); position < end;)
            {
                var offset = range.Offset + position - rangeStart;
                var inBlock = (int)(offset % blockSize);
                var length = (int)Math.Min(blockSize - inBlock, end - position);
                yield return (offset - inBlock, inBlock, (int)(position - blockAddress), length);
                position += length;
            }
            rangeStart += range.Length;
        }
    }
}
