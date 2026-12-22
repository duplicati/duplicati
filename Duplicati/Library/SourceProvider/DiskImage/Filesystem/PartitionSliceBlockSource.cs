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
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem;

/// <summary>
/// Gives access to a part of a backed up partition as if it was a partition of its own.
/// The part does not need to start at a block boundary: a block of it is put together
/// from the one or two blocks of the partition that hold it.
/// </summary>
/// <param name="source">Reads the blocks of the partition.</param>
/// <param name="blockSize">The block size the partition was backed up with, which is also the block size of the part.</param>
/// <param name="offset">The byte offset of the part in the partition.</param>
/// <param name="size">The size of the part in bytes.</param>
public sealed class PartitionSliceBlockSource(IImageBlockSource source, int blockSize, long offset, long size) : IImageBlockSource
{
    /// <inheritdoc />
    public Task FetchAsync(IReadOnlyCollection<long> blockAddresses, CancellationToken cancellationToken)
    {
        var addresses = new SortedSet<long>();
        foreach (var address in blockAddresses)
            addresses.UnionWith(SourceBlocks(address));
        return source.FetchAsync(addresses, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<byte[]?> ReadBlockAsync(long blockAddress, CancellationToken cancellationToken)
    {
        byte[]? result = null;
        var start = offset + blockAddress;
        var end = offset + Math.Min(blockAddress + blockSize, size);
        foreach (var address in SourceBlocks(blockAddress))
        {
            var data = await source.ReadBlockAsync(address, cancellationToken).ConfigureAwait(false);
            if (data == null)
                continue;

            var from = Math.Max(start, address);
            var length = Math.Min(end, address + data.Length) - from;
            result ??= new byte[end - start];
            if (length > 0)
                Array.Copy(data, from - address, result, from - start, length);
        }

        return result;
    }

    /// <inheritdoc />
    public void Release() => source.Release();

    /// <summary>
    /// Returns the addresses of the blocks of the partition that hold a block of the part.
    /// </summary>
    private IEnumerable<long> SourceBlocks(long blockAddress)
    {
        var start = offset + blockAddress;
        var end = offset + Math.Min(blockAddress + blockSize, size);
        for (var address = start - start % blockSize; address < end; address += blockSize)
            yield return address;
    }
}
