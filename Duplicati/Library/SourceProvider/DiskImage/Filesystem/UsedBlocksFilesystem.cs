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
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ntfs;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem;

/// <summary>
/// Represents a block of a partition where it is known if the block holds data that is in use.
/// </summary>
public class RawBlockFile : UnknownFilesystemFile
{
    /// <summary>
    /// Gets a value indicating whether the block contains any data that is in use.
    /// </summary>
    public bool IsAllocated { get; init; }

    /// <summary>
    /// Gets the last modification timestamp of the block. Blocks in use are always read, as
    /// only the unused space is known and not when the data was changed.
    /// </summary>
    public override DateTime? LastModified => IsAllocated ? DateTime.UtcNow : DateTime.UnixEpoch;
}

/// <summary>
/// Gives the same access to the raw blocks of a partition as <see cref="UnknownFilesystem"/>,
/// but the blocks that are not in use are not read. They are zeros in the backup.
/// </summary>
internal abstract class UsedBlocksFilesystem : UnknownFilesystem
{
    /// <summary>
    /// The size of the blocks that the partition is backed up in.
    /// </summary>
    protected readonly int m_blockSize;

    /// <summary>
    /// Tells which blocks hold data that is in use, or null if all blocks must be read.
    /// </summary>
    protected readonly bool[]? m_used;

    /// <summary>
    /// Initializes a new instance of the <see cref="UsedBlocksFilesystem"/> class.
    /// </summary>
    /// <param name="partition">The parent partition.</param>
    /// <param name="blockSize">The block size for reading.</param>
    /// <param name="type">The filesystem type to report.</param>
    /// <param name="used">Tells which blocks hold data that is in use, or null if all blocks must be read.</param>
    protected UsedBlocksFilesystem(IPartition partition, int blockSize, FileSystemType type, bool[]? used)
        : base(partition, blockSize, type)
    {
        m_blockSize = blockSize;
        m_used = used;
    }

    /// <inheritdoc />
    public override async IAsyncEnumerable<IFile> ListFilesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var file in base.ListFilesAsync(cancellationToken).ConfigureAwait(false))
            yield return new RawBlockFile
            {
                Address = file.Address,
                Size = file.Size,
                IsAllocated = m_used == null || m_used[file.Address!.Value / m_blockSize]
            };
    }

    /// <inheritdoc />
    public override Task<Stream> OpenReadStreamAsync(IFile file, CancellationToken cancellationToken)
        => file is RawBlockFile { IsAllocated: false }
            ? Task.FromResult<Stream>(new NtfsFilesystem.NtfsZeroStream((int)file.Size))
            : base.OpenReadStreamAsync(file, cancellationToken);
}
