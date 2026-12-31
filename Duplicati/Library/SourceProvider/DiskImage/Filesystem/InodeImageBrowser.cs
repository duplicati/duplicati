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
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem;

/// <summary>
/// The parts of an inode that are needed to list and read files.
/// </summary>
internal abstract class ImageInode
{
    public abstract bool IsDirectory { get; }
    public abstract bool IsFile { get; }
    /// <summary>The size in bytes.</summary>
    public abstract long Size { get; }
    public abstract DateTime LastModified { get; }
    /// <summary>The reason that the content cannot be read, or null if it can.</summary>
    public abstract string? UnreadableReason { get; }
    /// <summary>True if the content is stored in the inode.</summary>
    public abstract bool HasInlineData { get; }
    /// <summary>Reads content that is stored in the inode.</summary>
    public abstract byte[] ReadInlineData();
}

/// <summary>
/// Lists and reads single files from a Linux filesystem in a full disk backup. A folder is read when it
/// is listed, as a server can have too many files to read all of them first. An entry is identified by its
/// inode number. Only files and folders are listed, not symbolic links, devices and sockets.
/// </summary>
public abstract class InodeImageBrowser : IImageBrowser
{
    /// <summary>The largest folder that is read. A larger size is a sign of damage.</summary>
    private const long MaxFolderSize = 1024L * 1024 * 1024;

    /// <summary>The number of backup blocks that are written to the target in one step.</summary>
    private const int ChunkBlocks = 4;

    /// <summary>The number of bytes of the backup blocks with inodes and folders that are kept in memory.</summary>
    private const long MetadataCacheSize = 64L * 1024 * 1024;

    /// <summary>The number of entries of listed folders that are kept in memory.</summary>
    private const int MaxListedEntries = 200_000;

    /// <summary>
    /// A range of blocks of a file.
    /// </summary>
    /// <param name="FileBlock">The first block in the file.</param>
    /// <param name="Block">The first block in the filesystem.</param>
    /// <param name="Count">The number of blocks.</param>
    private protected readonly record struct Extent(long FileBlock, long Block, long Count);

    /// <summary>Reads the inodes, the folders and the block lists. Used with <see cref="m_metadataLock"/> held.</summary>
    private protected PartitionBlockReader MetadataReader { get; }
    /// <summary>Reads the content of files. It is separate, so folders can be listed while a file is read.</summary>
    private readonly PartitionBlockReader m_contentReader;
    private readonly SemaphoreSlim m_metadataLock = new(1, 1);
    /// <summary>The folders that were listed. Also the lock for itself and <see cref="m_listedEntries"/>.</summary>
    private readonly Dictionary<long, IReadOnlyList<ImageBrowseEntry>> m_folders = new();
    /// <summary>The number of entries in the folders that were listed.</summary>
    private int m_listedEntries;

    /// <summary>
    /// Creates a browser for one partition.
    /// </summary>
    /// <param name="metadata">Reads blocks of the partition from the backup, for the folders.</param>
    /// <param name="content">Reads blocks of the partition from the backup, for the content of files. It is used at the same time as the other one.</param>
    /// <param name="blockSize">The block size the partition was backed up with.</param>
    private protected InodeImageBrowser(IImageBlockSource metadata, IImageBlockSource content, int blockSize)
    {
        // Each folder that is opened needs inodes, which are often in the same blocks of the backup
        MetadataReader = new PartitionBlockReader(new CachedBlockSource(metadata, MetadataCacheSize), blockSize);
        m_contentReader = new PartitionBlockReader(content, blockSize);
    }

    /// <inheritdoc />
    public abstract long RootRecord { get; }

    /// <inheritdoc />
    public abstract bool WasInUse { get; }

    /// <summary>The size of the blocks of the filesystem. Throws if the filesystem is not loaded.</summary>
    private protected abstract int FilesystemBlockSize { get; }

    /// <summary>The number of blocks of the filesystem.</summary>
    private protected abstract long FilesystemBlockCount { get; }

    /// <summary>
    /// Reads the structures that are needed to find the inodes.
    /// </summary>
    private protected abstract Task LoadFilesystemAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Reads inodes, in one read of the backup. An inode that is not valid or not in use is left out.
    /// </summary>
    private protected abstract Task<Dictionary<long, ImageInode>> ReadInodesAsync(IEnumerable<long> numbers, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the names in a folder, with the inode numbers they point to.
    /// </summary>
    private protected abstract Task<List<(long Inode, string Name)>> ReadFolderNamesAsync(ImageInode inode, CancellationToken cancellationToken);

    /// <summary>
    /// Finds the blocks of a file or folder, in the order of the file. Blocks past the size, and
    /// blocks that read as zeros, are left out.
    /// </summary>
    private protected abstract Task<List<Extent>> ReadExtentsAsync(ImageInode file, CancellationToken cancellationToken);

    /// <inheritdoc />
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        await m_metadataLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadFilesystemAsync(cancellationToken).ConfigureAwait(false);
            lock (m_folders)
            {
                m_folders.Clear();
                m_listedEntries = 0;
            }
        }
        finally
        {
            MetadataReader.Release();
            m_metadataLock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ImageBrowseEntry>> ListFolderAsync(long folderRecord, CancellationToken cancellationToken)
    {
        _ = FilesystemBlockSize;
        if (TryGetListed(folderRecord, out var listed))
            return listed;

        await m_metadataLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Another request can have listed the folder while this one waited
            if (TryGetListed(folderRecord, out listed))
                return listed;

            var folder = (await ReadInodesAsync([folderRecord], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(folderRecord);
            if (folder is not { IsDirectory: true })
                return [];
            if (folder.UnreadableReason is { } reason)
                throw new NotSupportedException($"The folder cannot be read, because {reason}.");
            if (folder.Size is < 0 or > MaxFolderSize)
                throw new InvalidDataException("The size of the folder is not valid.");

            var names = await ReadFolderNamesAsync(folder, cancellationToken).ConfigureAwait(false);
            var inodes = await ReadInodesAsync(names.Select(x => x.Inode), cancellationToken).ConfigureAwait(false);

            var entries = new List<ImageBrowseEntry>();
            foreach (var (number, name) in names)
                if (inodes.TryGetValue(number, out var inode) && (inode.IsDirectory || inode.IsFile))
                    entries.Add(new ImageBrowseEntry(number, folderRecord, name, inode.IsDirectory, inode.IsDirectory ? 0 : inode.Size, inode.LastModified));

            var result = entries
                .OrderByDescending(x => x.IsDirectory)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Name, StringComparer.Ordinal)
                .ToArray();

            // Start again when the folders that were listed take too much memory
            lock (m_folders)
            {
                if (m_listedEntries + result.Length > MaxListedEntries)
                {
                    m_folders.Clear();
                    m_listedEntries = 0;
                }
                m_folders[folderRecord] = result;
                m_listedEntries += result.Length;
            }
            return result;
        }
        finally
        {
            MetadataReader.Release();
            m_metadataLock.Release();
        }
    }

    private bool TryGetListed(long folderRecord, [NotNullWhen(true)] out IReadOnlyList<ImageBrowseEntry>? entries)
    {
        lock (m_folders)
            return m_folders.TryGetValue(folderRecord, out entries);
    }

    /// <inheritdoc />
    public async Task CopyFileAsync(long recordNumber, Stream target, CancellationToken cancellationToken)
    {
        var filesystemBlockSize = FilesystemBlockSize;
        var (inode, extents) = await ReadFileLayoutAsync(recordNumber, cancellationToken).ConfigureAwait(false);
        if (inode.Size == 0)
            return;

        if (inode.HasInlineData)
        {
            var content = inode.ReadInlineData();
            if (content.Length < inode.Size)
                throw new InvalidDataException("The content of the file is shorter than its size.");
            await target.WriteAsync(content.AsMemory(0, (int)inode.Size), cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            // Fetch all the blocks of the file in one read of the backup
            var addresses = new SortedSet<long>();
            foreach (var extent in extents)
                m_contentReader.AddBlocks(addresses, extent.Block * filesystemBlockSize, extent.Count * filesystemBlockSize);
            await m_contentReader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

            var position = 0L;
            var chunkSize = (long)m_contentReader.BlockSize * ChunkBlocks;
            foreach (var extent in extents)
            {
                await WriteZerosAsync(target, extent.FileBlock * filesystemBlockSize - position, cancellationToken).ConfigureAwait(false);
                position = extent.FileBlock * filesystemBlockSize;

                var length = Math.Min(extent.Count * filesystemBlockSize, inode.Size - position);
                for (var done = 0L; done < length; done += chunkSize)
                {
                    var data = await m_contentReader.ReadAsync(extent.Block * filesystemBlockSize + done, (int)Math.Min(chunkSize, length - done), cancellationToken).ConfigureAwait(false);
                    await target.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                }
                position += length;
            }

            await WriteZerosAsync(target, inode.Size - position, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            m_contentReader.Release();
        }
    }

    /// <summary>
    /// Reads the inode of a file and the list of its blocks, which is empty if the content is in the inode.
    /// </summary>
    private async Task<(ImageInode Inode, IReadOnlyList<Extent> Extents)> ReadFileLayoutAsync(long recordNumber, CancellationToken cancellationToken)
    {
        await m_metadataLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var inode = (await ReadInodesAsync([recordNumber], cancellationToken).ConfigureAwait(false)).GetValueOrDefault(recordNumber)
                ?? throw new FileNotFoundException($"There is no file with inode {recordNumber}.");
            if (inode.IsDirectory)
                throw new InvalidOperationException("The entry is a folder.");
            if (!inode.IsFile)
                throw new NotSupportedException("The entry is not a regular file.");
            if (inode.UnreadableReason is { } reason)
                throw new NotSupportedException($"The file cannot be read, because {reason}.");

            return (inode, inode.Size == 0 || inode.HasInlineData ? [] : await ReadExtentsAsync(inode, cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            MetadataReader.Release();
            m_metadataLock.Release();
        }
    }

    /// <summary>
    /// Writes the parts of a file that are not stored.
    /// </summary>
    private static async Task WriteZerosAsync(Stream target, long count, CancellationToken cancellationToken)
    {
        if (count <= 0)
            return;
        var zeros = new byte[Math.Min(count, 1024 * 1024)];
        for (; count > 0; count -= zeros.Length)
            await target.WriteAsync(zeros.AsMemory(0, (int)Math.Min(count, zeros.Length)), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds a name of a folder, unless it cannot be the name of an entry.
    /// </summary>
    private protected static void AddName(List<(long Inode, string Name)> names, long inode, ReadOnlySpan<byte> data)
    {
        var name = Encoding.UTF8.GetString(data);
        if (name is not ("" or "." or "..") && !name.Contains('/') && !name.Contains('\0'))
            names.Add((inode, name));
    }

    /// <summary>
    /// Sorts and checks the block list of a file, and joins the parts that follow each other.
    /// </summary>
    private protected List<Extent> NormalizeExtents(IEnumerable<Extent> found, long blockCount)
    {
        var result = new List<Extent>();
        var next = 0L;
        foreach (var extent in found.OrderBy(x => x.FileBlock))
        {
            if (extent.FileBlock >= blockCount)
                break;
            if (extent.FileBlock < next || extent.Block <= 0 || extent.Block + extent.Count > FilesystemBlockCount)
                throw new InvalidDataException("The block list of the file is damaged.");
            var count = Math.Min(extent.Count, blockCount - extent.FileBlock);
            next = extent.FileBlock + count;

            if (result.Count > 0 && result[^1].FileBlock + result[^1].Count == extent.FileBlock && result[^1].Block + result[^1].Count == extent.Block)
                result[^1] = result[^1] with { Count = result[^1].Count + count };
            else
                result.Add(extent with { Count = count });
        }
        return result;
    }

    /// <summary>
    /// Reads blocks with block numbers, in one read of the backup.
    /// </summary>
    private protected async Task<List<byte[]>> ReadIndexBlocksAsync(IReadOnlyList<long> blocks, HashSet<long> seen, CancellationToken cancellationToken)
    {
        var addresses = new SortedSet<long>();
        foreach (var block in blocks)
        {
            // Each block is used once, so this also stops at a loop
            if (block <= 0 || block >= FilesystemBlockCount || !seen.Add(block))
                throw new InvalidDataException("The block list of the file is damaged.");
            MetadataReader.AddBlocks(addresses, block * FilesystemBlockSize, FilesystemBlockSize);
        }
        await MetadataReader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

        var result = new List<byte[]>();
        foreach (var block in blocks)
            result.Add(await MetadataReader.ReadAsync(block * FilesystemBlockSize, FilesystemBlockSize, cancellationToken).ConfigureAwait(false));
        return result;
    }
}
