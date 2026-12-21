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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Utility;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ntfs;

/// <summary>
/// Batches reads from the catalog of one partition in one backup snapshot.
/// The caller must bind the restore operation to the same snapshot as the catalog.
/// </summary>
/// <param name="catalog">The archived block paths, keyed by partition offset.</param>
/// <param name="restore">Restores exactly the given archived paths into an empty temporary folder.</param>
public sealed class NtfsBackupBlockSource(
    IReadOnlyDictionary<long, string> catalog,
    Func<string[], string, CancellationToken, Task> restore) : INtfsBlockSource, IDisposable
{
    private readonly List<TempFolder> m_folders = new();
    private readonly Dictionary<long, string> m_blocks = new();

    /// <inheritdoc />
    public async Task FetchAsync(IReadOnlyCollection<long> blockAddresses, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requested = blockAddresses.Distinct().Where(catalog.ContainsKey).ToArray();
        if (requested.Length == 0)
            return;

        var folder = new TempFolder();
        try
        {
            await restore(requested.Select(address => catalog[address]).ToArray(), folder, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var restored = Directory.EnumerateFiles(folder, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).ToDictionary(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase);

            // Missing uncataloged blocks are zero-filled, but failure to restore
            // a block present in the catalog must not silently corrupt a download.
            foreach (var address in requested)
                if (!restored.ContainsKey(address.ToString("X016", CultureInfo.InvariantCulture)))
                    throw new InvalidDataException("A block listed in the backup could not be restored.");

            foreach (var address in requested)
                m_blocks[address] = restored[address.ToString("X016", CultureInfo.InvariantCulture)];
            m_folders.Add(folder);
        }
        catch
        {
            folder.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<byte[]?> ReadBlockAsync(long blockAddress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (m_blocks.TryGetValue(blockAddress, out var path))
            return await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        if (catalog.ContainsKey(blockAddress))
            throw new InvalidOperationException("The requested block was not fetched.");
        return null;
    }

    /// <inheritdoc />
    public void Release()
    {
        m_blocks.Clear();
        foreach (var folder in m_folders)
            folder.Dispose();
        m_folders.Clear();
    }

    /// <inheritdoc />
    public void Dispose() => Release();
}
