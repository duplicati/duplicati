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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem;

/// <summary>
/// Gives access to the blocks of a backed up partition.
/// Reading blocks from a backup has a large cost per call, so a browser asks
/// for all the blocks it needs at once, and then reads them one by one.
/// </summary>
public interface IImageBlockSource
{
    /// <summary>
    /// Makes blocks available for reading, in one read of the backup.
    /// </summary>
    /// <param name="blockAddresses">The byte offsets of the blocks in the partition, each a multiple of the block size.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task FetchAsync(IReadOnlyCollection<long> blockAddresses, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a block that was fetched.
    /// </summary>
    /// <param name="blockAddress">The byte offset of the block in the partition.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The block data, or null if the block is not in the backup and reads as zeros.</returns>
    Task<byte[]?> ReadBlockAsync(long blockAddress, CancellationToken cancellationToken);

    /// <summary>
    /// Frees the blocks that were fetched.
    /// </summary>
    void Release();
}

/// <summary>
/// A file or folder in a backed up partition.
/// </summary>
/// <param name="RecordNumber">The number the browser uses to open the entry.</param>
/// <param name="ParentRecord">The number of the folder that holds the entry.</param>
/// <param name="Name">The name of the entry.</param>
/// <param name="IsDirectory">True if the entry is a folder.</param>
/// <param name="Size">The size of the file content in bytes, 0 for folders.</param>
/// <param name="LastModified">The last modification time, in UTC.</param>
public sealed record ImageBrowseEntry(long RecordNumber, long ParentRecord, string Name, bool IsDirectory, long Size, DateTime LastModified);

/// <summary>
/// Lists and reads single files from a file system in a full disk backup, without restoring the partition.
/// </summary>
public interface IImageBrowser
{
    /// <summary>
    /// The number of the root folder.
    /// </summary>
    long RootRecord { get; }

    /// <summary>
    /// True if listing a folder reads from the backup, so it cannot run at the same time as another read.
    /// </summary>
    bool ReadsFoldersOnDemand { get; }

    /// <summary>
    /// True if the file system was in use during the backup, so the latest changes to its files and
    /// folders can be missing, and a file that was changed can have the wrong content. Set by loading.
    /// </summary>
    bool WasInUse { get; }

    /// <summary>
    /// Reads the file system structures that are needed to list the folders.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task LoadAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Lists the content of a folder, folders first.
    /// </summary>
    /// <param name="folderRecord">The number of the folder.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The entries in the folder.</returns>
    Task<IReadOnlyList<ImageBrowseEntry>> ListFolderAsync(long folderRecord, CancellationToken cancellationToken);

    /// <summary>
    /// Writes the content of a file to a stream.
    /// </summary>
    /// <param name="recordNumber">The number of the file.</param>
    /// <param name="target">The stream to write to.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    Task CopyFileAsync(long recordNumber, Stream target, CancellationToken cancellationToken);
}

/// <summary>
/// Keeps blocks in memory after they are released, so that blocks that are read again and again,
/// such as those with the inodes of a file system, are read from the backup once.
/// </summary>
internal sealed class CachedBlockSource : IImageBlockSource
{
    private readonly IImageBlockSource m_source;
    private readonly long m_maxSize;
    private readonly Dictionary<long, LinkedListNode<(long Address, byte[]? Data)>> m_blocks = new();
    /// <summary>The blocks, with the one that was used last at the start.</summary>
    private readonly LinkedList<(long Address, byte[]? Data)> m_order = new();
    private long m_size;

    /// <summary>
    /// Creates a cache for the blocks of one partition.
    /// </summary>
    /// <param name="source">Reads blocks of the partition from the backup.</param>
    /// <param name="maxSize">The number of bytes that can be kept.</param>
    public CachedBlockSource(IImageBlockSource source, long maxSize)
    {
        ArgumentNullException.ThrowIfNull(source);
        m_source = source;
        m_maxSize = maxSize;
    }

    /// <summary>
    /// True to keep the blocks that are read. Blocks with the content of a file are not worth keeping.
    /// </summary>
    public bool KeepBlocks { get; set; } = true;

    /// <inheritdoc />
    public async Task FetchAsync(IReadOnlyCollection<long> blockAddresses, CancellationToken cancellationToken)
    {
        var missing = blockAddresses.Where(x => !m_blocks.ContainsKey(x)).ToArray();
        if (missing.Length > 0)
            await m_source.FetchAsync(missing, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<byte[]?> ReadBlockAsync(long blockAddress, CancellationToken cancellationToken)
    {
        if (m_blocks.TryGetValue(blockAddress, out var node))
        {
            m_order.Remove(node);
            m_order.AddFirst(node);
            return node.Value.Data;
        }

        var data = await m_source.ReadBlockAsync(blockAddress, cancellationToken).ConfigureAwait(false);
        // A kept block was left out of a fetch, so blocks are only removed when the fetched blocks are
        // released. Until then, a block is not kept if there is no room for it.
        if (KeepBlocks && m_size + (data?.Length ?? 0) <= m_maxSize)
        {
            m_blocks[blockAddress] = m_order.AddFirst((blockAddress, data));
            m_size += data?.Length ?? 0;
        }
        return data;
    }

    /// <summary>
    /// Frees the blocks that were fetched. The blocks in memory are kept, but when they
    /// fill more than half of the room, the ones that were not used for the longest time are removed.
    /// </summary>
    public void Release()
    {
        while (m_size > m_maxSize / 2 && m_order.Last is { } last)
        {
            m_order.RemoveLast();
            m_blocks.Remove(last.Value.Address);
            m_size -= last.Value.Data?.Length ?? 0;
        }
        m_source.Release();
    }
}

/// <summary>
/// Reads byte ranges of a partition from an <see cref="IImageBlockSource"/>, fetching
/// each block once until the blocks are released.
/// </summary>
internal sealed class PartitionBlockReader
{
    private readonly IImageBlockSource m_source;
    private readonly HashSet<long> m_fetched = new();
    private long m_lastBlockAddress = -1;
    private byte[]? m_lastBlock;

    /// <summary>
    /// Creates a reader for one partition.
    /// </summary>
    /// <param name="source">Reads blocks of the partition from the backup.</param>
    /// <param name="blockSize">The block size the partition was backed up with.</param>
    public PartitionBlockReader(IImageBlockSource source, int blockSize)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (blockSize <= 0 || blockSize % 512 != 0)
            throw new ArgumentOutOfRangeException(nameof(blockSize), "The block size must be a positive multiple of 512.");
        m_source = source;
        BlockSize = blockSize;
    }

    /// <summary>
    /// The block size the partition was backed up with.
    /// </summary>
    public int BlockSize { get; }

    /// <summary>
    /// Adds the addresses of the blocks that hold a byte range.
    /// </summary>
    public void AddBlocks(ISet<long> addresses, long offset, long length)
    {
        if (length <= 0)
            return;
        for (var block = offset / BlockSize; block <= (offset + length - 1) / BlockSize; block++)
            addresses.Add(block * BlockSize);
    }

    /// <summary>
    /// Fetches the blocks that are not fetched yet, in one read of the backup.
    /// </summary>
    public async Task FetchAsync(IEnumerable<long> addresses, CancellationToken cancellationToken)
    {
        var missing = addresses.Where(x => !m_fetched.Contains(x)).ToList();
        if (missing.Count == 0)
            return;

        await m_source.FetchAsync(missing, cancellationToken).ConfigureAwait(false);
        m_fetched.UnionWith(missing);
    }

    /// <summary>
    /// Frees the fetched blocks.
    /// </summary>
    public void Release()
    {
        m_fetched.Clear();
        m_lastBlockAddress = -1;
        m_lastBlock = null;
        m_source.Release();
    }

    /// <summary>
    /// Reads a byte range of the partition, fetching the blocks that are not fetched yet.
    /// A block that is missing or short reads as zeros.
    /// </summary>
    public async Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken)
    {
        var addresses = new SortedSet<long>();
        AddBlocks(addresses, offset, length);
        await FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

        var result = new byte[length];
        foreach (var blockStart in addresses)
        {
            if (blockStart != m_lastBlockAddress)
            {
                m_lastBlock = await m_source.ReadBlockAsync(blockStart, cancellationToken).ConfigureAwait(false) ?? Array.Empty<byte>();
                m_lastBlockAddress = blockStart;
            }

            var data = m_lastBlock!;
            var from = Math.Max(offset, blockStart);
            var to = Math.Min(offset + length, blockStart + BlockSize);
            var available = Math.Min(to, blockStart + data.Length) - from;
            if (available > 0)
                Array.Copy(data, from - blockStart, result, from - offset, available);
        }

        return result;
    }
}
