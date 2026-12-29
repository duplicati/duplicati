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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ntfs;

/// <summary>
/// Lists and reads single files from an NTFS partition in a full disk backup,
/// without restoring the partition. Only the blocks that hold the MFT and the
/// requested file are fetched.
/// </summary>
public sealed class NtfsImageBrowser : IImageBrowser
{
    /// <summary>
    /// The MFT record number of the root folder.
    /// </summary>
    public const long RootDirectoryRecord = 5;

    private const uint AttributeStandardInformation = 0x10;
    private const uint AttributeFileName = 0x30;
    private const uint AttributeData = 0x80;
    private const uint AttributeReparsePoint = 0xC0;
    private const uint AttributeEnd = 0xFFFFFFFF;
    private const uint ReparseTagWof = 0x80000017;
    private const ushort AttributeFlagCompressedMask = 0x00FF;
    private const ushort AttributeFlagEncrypted = 0x4000;
    private const byte FileNameNamespaceDos = 2;
    private const long RecordReferenceMask = 0x0000FFFFFFFFFFFF;
    private const int FirstUserRecord = 24;
    private const int ChunkBlocks = 32;

    private readonly PartitionBlockReader m_reader;
    private readonly Dictionary<long, FileRecord> m_records = new();
    private readonly Dictionary<long, List<ImageBrowseEntry>> m_children = new();
    private NtfsBootSector m_bootSector;
    private bool m_loaded;

    /// <summary>
    /// The parts of an MFT record that are needed to list and read a file.
    /// </summary>
    private sealed class FileRecord
    {
        public bool InUse;
        public bool IsBase;
        public bool IsDirectory;
        public DateTime LastModified = DateTime.UnixEpoch;
        public readonly List<(long Parent, string Name, byte Namespace)> Names = new();
        public byte[]? ResidentData;
        public long DataSize;
        /// <summary>
        /// The number of bytes of a non-resident stream that were written; the rest
        /// up to <see cref="DataSize"/> reads as zeros, whatever the clusters hold.
        /// </summary>
        public long InitializedSize = -1;
        public ushort DataFlags;
        /// <summary>
        /// The content is in the stream WofCompressedData, and the file itself is a sparse run.
        /// </summary>
        public bool IsSystemCompressed;
        public readonly List<(long StartVcn, List<(long startCluster, long clusterCount)> Runs)> DataRuns = new();
    }

    /// <summary>
    /// Creates a browser for one backed up NTFS partition.
    /// </summary>
    /// <param name="source">Reads blocks of the partition from the backup.</param>
    /// <param name="blockSize">The block size the partition was backed up with.</param>
    public NtfsImageBrowser(IImageBlockSource source, int blockSize)
    {
        m_reader = new PartitionBlockReader(source, blockSize);
    }

    /// <inheritdoc />
    public long RootRecord => RootDirectoryRecord;

    /// <inheritdoc />
    public bool ReadsFoldersOnDemand => false;

    /// <inheritdoc />
    public bool WasInUse => false;

    /// <summary>
    /// The number of files and folders found in the MFT.
    /// </summary>
    public int EntryCount => m_records.Count(x => x.Value.IsBase && x.Value.InUse);

    /// <summary>
    /// Reads the boot sector and the whole MFT.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (m_loaded)
            return;

        try
        {
            await LoadMftAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseBlocks();
        }

        BuildFolders();
        m_loaded = true;
    }

    private async Task LoadMftAsync(CancellationToken cancellationToken)
    {
        var boot = await ReadAsync(0, 512, cancellationToken).ConfigureAwait(false);
        m_bootSector = new NtfsBootSector(boot);

        var recordSize = m_bootSector.MftRecordSize;
        var clusterSize = m_bootSector.ClusterSize;

        // Record 0 describes the MFT itself
        var mftRecord = await ReadAsync(m_bootSector.MftByteOffset, recordSize, cancellationToken).ConfigureAwait(false);
        var mft = new FileRecord();
        if (!ParseRecord(mftRecord, mft, out _) || mft.DataRuns.Count == 0)
            throw new InvalidDataException("The first MFT record could not be read.");

        var mftClusters = (mft.DataSize + clusterSize - 1) / clusterSize;
        var mappedClusters = mft.DataRuns.Sum(x => x.Runs.Sum(r => r.clusterCount));
        if (mappedClusters < mftClusters)
            throw new NotSupportedException("The MFT is split across several records, which is not supported yet.");

        var totalRecords = mft.DataSize / recordSize;

        // Fetch the whole MFT in one read of the backup
        await FetchRunsAsync(OrderedRuns(mft), mft.DataSize, cancellationToken).ConfigureAwait(false);

        long recordNumber = 0;
        var remaining = mft.DataSize;
        foreach (var (startCluster, clusterCount) in OrderedRuns(mft))
        {
            if (remaining <= 0)
                break;
            var runBytes = Math.Min(clusterCount * clusterSize, remaining);
            remaining -= runBytes;
            var chunkSize = (long)m_reader.BlockSize * ChunkBlocks;
            chunkSize -= chunkSize % recordSize;
            for (long pos = 0; pos < runBytes && recordNumber < totalRecords; pos += chunkSize)
            {
                var length = (int)Math.Min(chunkSize, runBytes - pos);
                var chunk = await ReadAsync(startCluster * clusterSize + pos, length, cancellationToken).ConfigureAwait(false);
                for (var i = 0; i + recordSize <= chunk.Length && recordNumber < totalRecords; i += recordSize, recordNumber++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AddRecord(recordNumber, chunk.AsSpan(i, recordSize).ToArray());
                }
            }
        }
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ImageBrowseEntry>> ListFolderAsync(long folderRecord, CancellationToken cancellationToken)
        => Task.FromResult(ListFolder(folderRecord));

    /// <summary>
    /// Lists the content of a folder, folders first.
    /// </summary>
    /// <param name="folderRecord">The number of the folder.</param>
    /// <returns>The entries in the folder.</returns>
    public IReadOnlyList<ImageBrowseEntry> ListFolder(long folderRecord)
    {
        EnsureLoaded();
        return m_children.TryGetValue(folderRecord, out var entries)
            ? entries
            : Array.Empty<ImageBrowseEntry>();
    }

    /// <summary>
    /// Finds an entry by its path, such as "Users/Public/file.txt".
    /// The match ignores case, as Windows does.
    /// </summary>
    /// <param name="path">The path, separated with "/" or "\".</param>
    /// <returns>The entry, or null if it is not found.</returns>
    public ImageBrowseEntry? Find(string path)
    {
        EnsureLoaded();
        var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return new ImageBrowseEntry(RootDirectoryRecord, RootDirectoryRecord, "", true, 0, m_records.TryGetValue(RootDirectoryRecord, out var root) ? root.LastModified : DateTime.UnixEpoch);

        ImageBrowseEntry? current = null;
        var folder = RootDirectoryRecord;
        foreach (var part in parts)
        {
            current = ListFolder(folder).FirstOrDefault(x => string.Equals(x.Name, part, StringComparison.OrdinalIgnoreCase));
            if (current == null)
                return null;
            folder = current.RecordNumber;
        }

        return current;
    }

    /// <summary>
    /// Writes the content of a file to a stream.
    /// </summary>
    /// <param name="recordNumber">The MFT record number of the file.</param>
    /// <param name="target">The stream to write to.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task CopyFileAsync(long recordNumber, Stream target, CancellationToken cancellationToken)
    {
        EnsureLoaded();
        if (!m_records.TryGetValue(recordNumber, out var record) || !record.IsBase || !record.InUse)
            throw new FileNotFoundException($"There is no file with MFT record {recordNumber}.");
        if (record.IsDirectory)
            throw new InvalidOperationException("The entry is a folder.");

        if (record.ResidentData != null)
        {
            await target.WriteAsync(record.ResidentData.AsMemory(0, (int)Math.Min(record.DataSize, record.ResidentData.Length)), cancellationToken).ConfigureAwait(false);
            return;
        }

        if ((record.DataFlags & AttributeFlagEncrypted) != 0)
            throw new NotSupportedException("The file is encrypted with EFS and cannot be read from the backup.");
        if ((record.DataFlags & AttributeFlagCompressedMask) != 0)
            throw new NotSupportedException("The file is NTFS compressed, which is not supported yet.");
        if (record.IsSystemCompressed)
            throw new NotSupportedException("The file is compressed by Windows (CompactOS), which is not supported yet.");

        try
        {
            // Fetch all the blocks of the file in one read of the backup; the part
            // past the initialized size is not read, as it is returned as zeros
            await FetchRunsAsync(OrderedRuns(record), ValidSize(record), cancellationToken).ConfigureAwait(false);
            await CopyRunsAsync(record, target, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseBlocks();
        }
    }

    private async Task CopyRunsAsync(FileRecord record, Stream target, CancellationToken cancellationToken)
    {
        var clusterSize = (long)m_bootSector.ClusterSize;
        var remaining = record.DataSize;
        var valid = ValidSize(record);
        var fileOffset = 0L;
        var chunkSize = (long)m_reader.BlockSize * ChunkBlocks;
        foreach (var (startCluster, clusterCount) in OrderedRuns(record))
        {
            var runBytes = Math.Min(clusterCount * clusterSize, remaining);
            for (long pos = 0; pos < runBytes; pos += chunkSize)
            {
                var length = (int)Math.Min(chunkSize, runBytes - pos);
                // Bytes past the initialized size read as zeros, as on Windows
                var readable = (int)Math.Clamp(valid - fileOffset, 0, length);
                byte[] data;
                if (startCluster == 0 || readable == 0)
                    data = new byte[length]; // Sparse run, or not initialized
                else
                {
                    data = await ReadAsync(startCluster * clusterSize + pos, readable, cancellationToken).ConfigureAwait(false);
                    if (readable < length)
                        Array.Resize(ref data, length);
                }
                await target.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                fileOffset += length;
            }

            remaining -= runBytes;
            if (remaining <= 0)
                break;
        }

        // Clusters past the last run are not allocated and read as zeros
        if (remaining > 0)
            await target.WriteAsync(new byte[remaining], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The number of bytes of a non-resident stream that hold data, see <see cref="FileRecord.InitializedSize"/>.
    /// </summary>
    private static long ValidSize(FileRecord record)
        => record.InitializedSize < 0 ? record.DataSize : Math.Min(record.InitializedSize, record.DataSize);

    private void EnsureLoaded()
    {
        if (!m_loaded)
            throw new InvalidOperationException("Call LoadAsync first.");
    }

    private static IEnumerable<(long startCluster, long clusterCount)> OrderedRuns(FileRecord record)
        => record.DataRuns.OrderBy(x => x.StartVcn).SelectMany(x => x.Runs);

    private void AddRecord(long recordNumber, byte[] data)
    {
        var temp = new FileRecord();
        if (!ParseRecord(data, temp, out var baseRecord))
            return;

        // An extension record holds more attributes of its base record
        var isBase = baseRecord == 0;
        var key = isBase ? recordNumber : baseRecord;
        if (!m_records.TryGetValue(key, out var target))
            m_records[key] = target = new FileRecord();

        if (isBase)
        {
            target.IsBase = true;
            target.InUse = temp.InUse;
            target.IsDirectory = temp.IsDirectory;
        }

        if (temp.LastModified != DateTime.UnixEpoch)
            target.LastModified = temp.LastModified;
        target.Names.AddRange(temp.Names);
        target.IsSystemCompressed |= temp.IsSystemCompressed;
        if (temp.ResidentData != null)
            target.ResidentData = temp.ResidentData;
        if (temp.DataRuns.Count > 0)
        {
            target.DataRuns.AddRange(temp.DataRuns);
            // Only the attribute that starts at VCN 0 has the size and flags
            if (temp.DataRuns.Any(x => x.StartVcn == 0))
            {
                target.DataSize = temp.DataSize;
                target.InitializedSize = temp.InitializedSize;
                target.DataFlags = temp.DataFlags;
            }
        }
        else if (temp.ResidentData != null)
        {
            target.DataSize = temp.DataSize;
        }
    }

    /// <summary>
    /// Parses the attributes of one MFT record.
    /// </summary>
    /// <param name="data">The record data, fixed up in place.</param>
    /// <param name="record">The record to fill.</param>
    /// <param name="baseRecord">The base record number, or 0 if this is a base record.</param>
    /// <returns>False if the record is empty or damaged.</returns>
    private static bool ParseRecord(byte[] data, FileRecord record, out long baseRecord)
    {
        baseRecord = 0;
        if (data.Length < 0x30 || data[0] != (byte)'F' || data[1] != (byte)'I' || data[2] != (byte)'L' || data[3] != (byte)'E')
            return false;

        try
        {
            NtfsBitmap.ApplyFixupArray(data.AsSpan());
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException)
        {
            return false;
        }

        var flags = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0x16));
        record.InUse = (flags & 0x01) != 0;
        record.IsDirectory = (flags & 0x02) != 0;
        baseRecord = (long)(BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(0x20)) & RecordReferenceMask);

        var used = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0x18)), (uint)data.Length);
        int offset = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(0x14));
        while (offset + 0x18 <= used)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));
            if (type == AttributeEnd)
                break;
            var length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset + 4));
            if (length < 0x18 || offset + length > used)
                break;

            var attribute = data.AsSpan(offset, length);
            try
            {
                ParseAttribute(type, attribute, record);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or InvalidDataException)
            {
                // A damaged attribute is skipped, the rest of the record is still useful
            }

            offset += length;
        }

        return true;
    }

    private static void ParseAttribute(uint type, ReadOnlySpan<byte> attribute, FileRecord record)
    {
        var nonResident = attribute[0x08] != 0;
        var nameLength = attribute[0x09];
        var attributeFlags = BinaryPrimitives.ReadUInt16LittleEndian(attribute.Slice(0x0C));

        switch (type)
        {
            case AttributeStandardInformation when !nonResident:
                {
                    var value = ResidentValue(attribute);
                    if (value.Length >= 0x10)
                        record.LastModified = NtfsMftWalker.ParseFileTime(BinaryPrimitives.ReadInt64LittleEndian(value.Slice(0x08)));
                    break;
                }
            case AttributeFileName when !nonResident:
                {
                    var value = ResidentValue(attribute);
                    var parent = (long)(BinaryPrimitives.ReadUInt64LittleEndian(value) & RecordReferenceMask);
                    var chars = value[0x40];
                    var nameSpace = value[0x41];
                    var name = Encoding.Unicode.GetString(value.Slice(0x42, chars * 2));
                    record.Names.Add((parent, name, nameSpace));
                    break;
                }
            case AttributeReparsePoint when !nonResident:
                record.IsSystemCompressed = BinaryPrimitives.ReadUInt32LittleEndian(ResidentValue(attribute)) == ReparseTagWof;
                break;
            // Only the unnamed data stream is the file content; named streams are alternate data streams
            case AttributeData when nameLength == 0:
                if (!nonResident)
                {
                    var value = ResidentValue(attribute);
                    record.ResidentData = value.ToArray();
                    record.DataSize = value.Length;
                }
                else
                {
                    var startVcn = BinaryPrimitives.ReadInt64LittleEndian(attribute.Slice(0x10));
                    var runsOffset = BinaryPrimitives.ReadUInt16LittleEndian(attribute.Slice(0x20));
                    if (startVcn == 0)
                    {
                        record.DataSize = BinaryPrimitives.ReadInt64LittleEndian(attribute.Slice(0x30));
                        record.InitializedSize = BinaryPrimitives.ReadInt64LittleEndian(attribute.Slice(0x38));
                        record.DataFlags = attributeFlags;
                    }
                    record.DataRuns.Add((startVcn, NtfsBitmap.ParseDataRuns(attribute, runsOffset)));
                }
                break;
        }
    }

    private static ReadOnlySpan<byte> ResidentValue(ReadOnlySpan<byte> attribute)
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(attribute.Slice(0x10));
        var offset = BinaryPrimitives.ReadUInt16LittleEndian(attribute.Slice(0x14));
        return attribute.Slice(offset, length);
    }

    private void BuildFolders()
    {
        m_children.Clear();
        foreach (var (number, record) in m_records)
        {
            if (!record.IsBase || !record.InUse || number == RootDirectoryRecord)
                continue;

            // The DOS 8.3 name is an alias; it is only used when the file has no other name
            var names = record.Names.Where(x => x.Namespace != FileNameNamespaceDos).ToList();
            if (names.Count == 0)
                names = record.Names;

            // A file with hard links is listed in every folder that links to it
            foreach (var (parent, name) in names.Select(x => (x.Parent, x.Name)).Distinct())
            {
                // NTFS metadata files such as $MFT are hidden
                if (number < FirstUserRecord && parent == RootDirectoryRecord && name.StartsWith('$'))
                    continue;

                if (!m_children.TryGetValue(parent, out var list))
                    m_children[parent] = list = new List<ImageBrowseEntry>();
                list.Add(new ImageBrowseEntry(number, parent, name, record.IsDirectory, record.IsDirectory ? 0 : record.DataSize, record.LastModified));
            }
        }

        foreach (var list in m_children.Values)
            list.Sort((a, b) => a.IsDirectory != b.IsDirectory
                ? (a.IsDirectory ? -1 : 1)
                : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
    }

    /// <summary>
    /// Fetches the blocks that hold the first <paramref name="length"/> bytes of a list of data runs.
    /// </summary>
    private async Task FetchRunsAsync(IEnumerable<(long startCluster, long clusterCount)> runs, long length, CancellationToken cancellationToken)
    {
        var clusterSize = (long)m_bootSector.ClusterSize;
        var addresses = new SortedSet<long>();
        foreach (var (startCluster, clusterCount) in runs)
        {
            if (length <= 0)
                break;
            var runBytes = Math.Min(clusterCount * clusterSize, length);
            length -= runBytes;
            // A sparse run has no blocks
            if (startCluster == 0)
                continue;
            AddBlocks(addresses, startCluster * clusterSize, runBytes);
        }

        await FetchAsync(addresses, cancellationToken).ConfigureAwait(false);
    }

    private void AddBlocks(ISet<long> addresses, long offset, long length) => m_reader.AddBlocks(addresses, offset, length);

    private Task FetchAsync(IEnumerable<long> addresses, CancellationToken cancellationToken) => m_reader.FetchAsync(addresses, cancellationToken);

    private void ReleaseBlocks() => m_reader.Release();

    private Task<byte[]> ReadAsync(long offset, int length, CancellationToken cancellationToken) => m_reader.ReadAsync(offset, length, cancellationToken);
}
