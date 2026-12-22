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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Partition;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ntfs;

/// <summary>
/// Walks the Master File Table (MFT) to find the timestamp and state of the allocated clusters.
/// This is analogous to Fat32DirectoryWalker for FAT32.
/// </summary>
/// <remarks>
/// The timestamp of a cluster is used by the block enumeration to decide whether a block has
/// to be re-read on the next backup. A timestamp that stays unchanged while the cluster content
/// changes silently drops that change from the backup, so the walker errs on the side of
/// "changed" for everything whose timestamp NTFS does not maintain:
/// <list type="bullet">
/// <item>All non-resident attributes are mapped, not only the unnamed <c>$DATA</c> stream
/// (directory indexes, named streams, attribute bitmaps, ...).</item>
/// <item>Extension records (files with an <c>$ATTRIBUTE_LIST</c>) carry no
/// <c>$STANDARD_INFORMATION</c>; their clusters use the timestamp of the base record.</item>
/// <item>A file uses the newest of its data modification time and its MFT change time, because
/// copying a file or calling SetFileTime preserves the former but updates the latter.</item>
/// <item>Directory index clusters also hold duplicated information of the children, so they use
/// the newest timestamp of the directory and of its children.</item>
/// <item>System metafiles (records 0-23) and everything below <c>$Extend</c> (for example
/// <c>$UsnJrnl</c>) do not update their timestamps when their content changes, so they are
/// always treated as changed.</item>
/// </list>
/// </remarks>
internal class NtfsMftWalker
{
    /// <summary>
    /// Magic number "FILE" at the start of an MFT record (little-endian: 0x454C4946).
    /// </summary>
    private const uint MFT_RECORD_MAGIC = 0x454C4946;

    /// <summary>
    /// MFT record flag indicating the record is in use.
    /// </summary>
    private const ushort MFT_RECORD_IN_USE = 0x0001;

    /// <summary>
    /// Attribute type code for $STANDARD_INFORMATION.
    /// </summary>
    private const uint ATTR_STANDARD_INFORMATION = 0x10;

    /// <summary>
    /// Attribute type code for $FILE_NAME.
    /// </summary>
    private const uint ATTR_FILE_NAME = 0x30;

    /// <summary>
    /// Attribute type code for $DATA.
    /// </summary>
    private const uint ATTR_DATA = 0x80;

    /// <summary>
    /// Attribute type code for $INDEX_ALLOCATION.
    /// </summary>
    private const uint ATTR_INDEX_ALLOCATION = 0xA0;

    /// <summary>
    /// Attribute type marking the end of the attribute list.
    /// </summary>
    private const uint ATTR_END = 0xFFFFFFFF;

    /// <summary>
    /// Flag indicating a non-resident attribute.
    /// </summary>
    private const byte ATTR_NON_RESIDENT_FLAG = 0x01;

    /// <summary>
    /// Offset to the flags field in the MFT record header.
    /// </summary>
    private const int FLAGS_OFFSET = 0x16;

    /// <summary>
    /// Offset to the first attribute offset field in the MFT record header.
    /// </summary>
    private const int FIRST_ATTRIBUTE_OFFSET = 0x14;

    /// <summary>
    /// Offset to the base record reference in the MFT record header (0 for base records).
    /// </summary>
    private const int BASE_RECORD_OFFSET = 0x20;

    /// <summary>
    /// Mask extracting the record number from a 64-bit MFT file reference.
    /// </summary>
    private const ulong FILE_REFERENCE_RECORD_MASK = 0x0000FFFFFFFFFFFF;

    /// <summary>
    /// Number of MFT records reserved for system metafiles.
    /// </summary>
    private const long SYSTEM_METAFILE_COUNT = 24;

    /// <summary>
    /// MFT record number of the $Extend directory.
    /// </summary>
    private const long EXTEND_RECORD_NUMBER = 11;

    /// <summary>
    /// MFT record number of the root directory.
    /// </summary>
    private const long ROOT_DIRECTORY_RECORD_NUMBER = 5;

    /// <summary>
    /// Maximum directory depth followed when checking whether a record is below $Extend.
    /// </summary>
    private const int MAX_PARENT_DEPTH = 64;

    /// <summary>
    /// Size of the chunks used when reading the MFT from the partition.
    /// </summary>
    private const int MFT_READ_CHUNK_SIZE = 1024 * 1024;

    /// <summary>
    /// Name of the directory holding the VSS shadow copy storage, in the volume root.
    /// </summary>
    private const string SYSTEM_VOLUME_INFORMATION = "System Volume Information";

    /// <summary>
    /// Suffix of the VSS shadow copy storage (diff area) file names.
    /// </summary>
    private const string SHADOW_STORAGE_SUFFIX = "{3808876b-c176-4e48-b7ae-04046e6cc752}";

    /// <summary>
    /// Volatile system files in the volume root whose content is not needed after a restore.
    /// </summary>
    private static readonly HashSet<string> RootSystemFileNames = new(StringComparer.OrdinalIgnoreCase) { "pagefile.sys", "hiberfil.sys", "swapfile.sys" };

    /// <summary>
    /// The boot sector containing NTFS geometry information.
    /// </summary>
    private readonly NtfsBootSector m_bootSector;

    /// <summary>
    /// The bitmap for cluster allocation information.
    /// </summary>
    private readonly NtfsBitmap m_bitmap;

    /// <summary>
    /// The partition for reading MFT data (null when using testing constructor).
    /// </summary>
    private readonly IPartition? m_partition;

    /// <summary>
    /// Function to get MFT record data for testing (null when using production constructor).
    /// </summary>
    private readonly Func<long, byte[]?>? m_mftRecordDataFunc;

    /// <summary>
    /// The runs of the allocated clusters. They are not stored per cluster, as a volume has
    /// hundreds of millions of clusters per TiB.
    /// </summary>
    private readonly List<ClusterRun> m_clusterRuns = [];

    /// <summary>
    /// The timestamp used for clusters that must always be treated as changed.
    /// </summary>
    private DateTime m_now;

    /// <summary>
    /// The timestamps of in-use base records that have a $STANDARD_INFORMATION attribute.
    /// </summary>
    private readonly Dictionary<long, DateTime> m_recordTimestamps = [];

    /// <summary>
    /// Maps in-use extension records to their base record.
    /// </summary>
    private readonly Dictionary<long, long> m_extensionBaseRecords = [];

    /// <summary>
    /// The (record, parent directory) pairs found in $FILE_NAME attributes.
    /// </summary>
    private readonly List<(long record, long parent)> m_parentLinks = [];

    /// <summary>
    /// The allocated runs of all non-resident attributes, keyed by the record holding them.
    /// </summary>
    private readonly List<(long record, bool isIndex, long startCluster, long clusterCount, long firstVcn)> m_attributeRuns = [];

    /// <summary>
    /// The record of the System Volume Information directory, if found.
    /// </summary>
    private long? m_systemVolumeInformationRecord;

    /// <summary>
    /// The records named like VSS shadow copy storage files, with their parent directory.
    /// </summary>
    private readonly List<(long record, long parent)> m_shadowStorageCandidates = [];

    /// <summary>
    /// The records of the page, hibernation and swap files in the volume root.
    /// </summary>
    private readonly HashSet<long> m_rootSystemFileRecords = [];

    /// <summary>
    /// The sorted, non-overlapping cluster runs of the skipped system files.
    /// </summary>
    private List<(long startCluster, long clusterCount)> m_skippedRuns = [];

    /// <summary>
    /// Gets or sets a value indicating whether the clusters of the page, hibernation and swap files
    /// in the volume root and of the VSS shadow copy storage files are collected as skipped.
    /// These files are recreated by Windows, and each VSS snapshot creates new shadow copy
    /// storage, so reading them makes every backup read gigabytes of data that is never used.
    /// </summary>
    public bool CollectSkippedSystemFiles { get; init; }

    /// <summary>
    /// Clusters that follow each other and belong to the same file or directory.
    /// </summary>
    /// <param name="Start">The first cluster.</param>
    /// <param name="Count">The number of clusters.</param>
    /// <param name="Timestamp">The modification time of the file or directory.</param>
    /// <param name="State">A value that changes when the clusters can have other content.</param>
    public readonly record struct ClusterRun(long Start, long Count, DateTime Timestamp, ulong State);

    /// <summary>
    /// Gets the runs of the allocated clusters, in no particular order. Runs can overlap on a damaged
    /// volume. Populated after calling <see cref="WalkAsync"/>.
    /// </summary>
    public IReadOnlyCollection<ClusterRun> ClusterRuns => m_clusterRuns;

    /// <summary>
    /// Gets a value indicating whether the MFT has been walked and the cluster runs populated.
    /// </summary>
    public bool HasWalked { get; private set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="NtfsMftWalker"/> class.
    /// Call <see cref="WalkAsync"/> to perform the MFT walk and populate the cluster runs.
    /// </summary>
    /// <param name="partition">The partition containing the NTFS filesystem.</param>
    /// <param name="bootSector">The parsed boot sector containing NTFS geometry.</param>
    /// <param name="bitmap">The bitmap for cluster allocation.</param>
    /// <exception cref="ArgumentNullException">Thrown if any parameter is null.</exception>
    public NtfsMftWalker(IPartition partition, NtfsBootSector bootSector, NtfsBitmap bitmap)
    {
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(bitmap);

        m_partition = partition;
        m_bootSector = bootSector;
        m_bitmap = bitmap;
        m_mftRecordDataFunc = null;
        HasWalked = false;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NtfsMftWalker"/> class for testing.
    /// This constructor allows direct specification of MFT record data without reading from a partition.
    /// Call <see cref="WalkAsync"/> to perform the MFT walk and populate the cluster runs.
    /// </summary>
    /// <param name="bootSector">The parsed boot sector containing NTFS geometry.</param>
    /// <param name="bitmap">The bitmap for cluster allocation.</param>
    /// <param name="mftRecordData">A function that returns MFT record data for a given record number.</param>
    /// <exception cref="ArgumentNullException">Thrown if any parameter is null.</exception>
    internal NtfsMftWalker(NtfsBootSector bootSector, NtfsBitmap bitmap, Func<long, byte[]?> mftRecordData)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        ArgumentNullException.ThrowIfNull(mftRecordData);

        m_bootSector = bootSector;
        m_bitmap = bitmap;
        m_partition = null;
        m_mftRecordDataFunc = mftRecordData;
        HasWalked = false;
    }

    /// <summary>
    /// Walks the MFT and builds the cluster runs.
    /// This method populates the <see cref="ClusterRuns"/> property.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the walker has already been walked.</exception>
    public async Task WalkAsync(CancellationToken cancellationToken = default)
    {
        if (HasWalked)
            throw new InvalidOperationException("The MFT walker has already been walked. Create a new instance to walk again.");

        m_now = DateTime.UtcNow;
        try
        {
            if (m_mftRecordDataFunc != null)
            {
                // Testing mode - use the provided function
                WalkMftWithData(m_mftRecordDataFunc, cancellationToken);
            }
            else if (m_partition != null)
            {
                // Production mode - read from partition
                await WalkMftAsync(m_partition, cancellationToken).ConfigureAwait(false);
            }

            BuildClusterRuns();

            // Mark the locations of the system metafile records (records 0-23) as changed
            MarkSystemMetafilesWithCurrentTimestamp();

            HasWalked = true;
        }
        catch
        {
            // Clear partial results on failure
            m_clusterRuns.Clear();
            throw;
        }
        finally
        {
            // The per-record state is only needed while building the runs
            m_recordTimestamps.Clear();
            m_extensionBaseRecords.Clear();
            m_parentLinks.Clear();
            m_attributeRuns.Clear();
            m_shadowStorageCandidates.Clear();
            m_rootSystemFileRecords.Clear();
        }
    }

    /// <summary>
    /// Checks whether a cluster belongs to a skipped system file (see <see cref="CollectSkippedSystemFiles"/>).
    /// </summary>
    /// <param name="cluster">The cluster number.</param>
    /// <returns><c>true</c> if the cluster content does not need to be backed up.</returns>
    public bool IsClusterSkipped(long cluster)
    {
        var low = 0;
        var high = m_skippedRuns.Count - 1;
        while (low <= high)
        {
            var mid = (low + high) / 2;
            var (start, count) = m_skippedRuns[mid];
            if (cluster < start)
                high = mid - 1;
            else if (cluster >= start + count)
                low = mid + 1;
            else
                return true;
        }

        return false;
    }

    /// <summary>
    /// Converts a Windows FILETIME (100ns ticks since 1601-01-01) to a DateTime.
    /// A FILETIME of 0 maps to DateTime.UnixEpoch as a sentinel value.
    /// </summary>
    /// <param name="filetime">The FILETIME value to convert.</param>
    /// <returns>The corresponding DateTime in UTC.</returns>
    internal static DateTime ParseFileTime(long filetime)
    {
        if (filetime == 0)
            return DateTime.UnixEpoch;

        try
        {
            return DateTime.FromFileTimeUtc(filetime);
        }
        catch (ArgumentOutOfRangeException)
        {
            // If the FILETIME is out of range, return UnixEpoch
            return DateTime.UnixEpoch;
        }
    }

    /// <summary>
    /// Walks the MFT from the partition asynchronously.
    /// The MFT is read through its own data runs, so a fragmented MFT is read correctly,
    /// and in large chunks instead of one read per record.
    /// </summary>
    /// <param name="partition">The partition to read from.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task WalkMftAsync(IPartition partition, CancellationToken cancellationToken)
    {
        var recordSize = m_bootSector.MftRecordSize;
        var clusterSize = (long)m_bootSector.ClusterSize;

        using var stream = await partition.OpenReadAsync(cancellationToken).ConfigureAwait(false);

        // Read MFT record 0 to get the data runs for the entire MFT
        var record = new byte[recordSize];
        stream.Seek(m_bootSector.MftByteOffset, SeekOrigin.Begin);
        await stream.ReadExactlyAsync(record, cancellationToken).ConfigureAwait(false);
        NtfsBitmap.ApplyFixupArray(record);
        var mftDataRuns = GetDataRunsFromRecord(record);

        var buffer = new byte[Math.Max(recordSize, MFT_READ_CHUNK_SIZE / recordSize * recordSize)];
        var recordNumber = 0L;
        foreach (var (startCluster, clusterCount) in mftDataRuns)
        {
            var remaining = clusterCount * clusterSize;
            if (startCluster == 0)
            {
                // Sparse run - no records stored here
                recordNumber += remaining / recordSize;
                continue;
            }

            var offset = startCluster * clusterSize;
            while (remaining >= recordSize)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var toRead = (int)Math.Min(buffer.Length, remaining - remaining % recordSize);
                stream.Seek(offset, SeekOrigin.Begin);
                await stream.ReadExactlyAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);

                for (var pos = 0; pos < toRead; pos += recordSize, recordNumber++)
                {
                    Buffer.BlockCopy(buffer, pos, record, 0, recordSize);
                    try
                    {
                        NtfsBitmap.ApplyFixupArray(record);
                    }
                    catch (InvalidDataException)
                    {
                        continue; // Unused or damaged record
                    }

                    ProcessMftRecordData(recordNumber, record);
                }

                offset += toRead;
                remaining -= toRead;
            }
        }
    }

    /// <summary>
    /// Walks the MFT using provided record data.
    /// </summary>
    /// <param name="mftRecordData">Function to get MFT record data.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private void WalkMftWithData(Func<long, byte[]?> mftRecordData, CancellationToken cancellationToken)
    {
        // First, read MFT record 0 to get the data runs for the entire MFT
        var record0Data = mftRecordData(0);
        if (record0Data == null)
            return;

        // Calculate total number of MFT records from data runs
        var totalMftRecords = CalculateTotalMftRecords(GetDataRunsFromRecord(record0Data));

        // Read all MFT records
        for (var recordNumber = 0L; recordNumber < totalMftRecords; recordNumber++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var recordData = mftRecordData(recordNumber);
            if (recordData != null)
                ProcessMftRecordData(recordNumber, recordData);
        }
    }

    /// <summary>
    /// Collects the timestamps, parent links and allocated runs of an MFT record.
    /// Records that cannot be parsed are skipped; their clusters stay unmapped and are
    /// therefore treated as changed by the block enumeration.
    /// </summary>
    /// <param name="recordNumber">The MFT record number.</param>
    /// <param name="recordData">The MFT record data, with the fixup array applied.</param>
    private void ProcessMftRecordData(long recordNumber, byte[] recordData)
    {
        if (recordData.Length < BASE_RECORD_OFFSET + 8)
            return;

        // Validate the FILE magic
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(recordData.AsSpan(0, 4));
        if (magic != MFT_RECORD_MAGIC)
            return; // Invalid record, skip

        // Check if the record is in use
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(recordData.AsSpan(FLAGS_OFFSET, 2));
        if ((flags & MFT_RECORD_IN_USE) == 0)
            return; // Deleted record, skip

        var baseRecord = (long)(BinaryPrimitives.ReadUInt64LittleEndian(recordData.AsSpan(BASE_RECORD_OFFSET, 8)) & FILE_REFERENCE_RECORD_MASK);
        var owner = baseRecord == 0 ? recordNumber : baseRecord;

        DateTime? timestamp = null;
        var runs = new List<(bool isIndex, long startCluster, long clusterCount, long firstVcn)>();
        var parents = new List<long>();

        try
        {
            var attributeOffset = (int)BinaryPrimitives.ReadUInt16LittleEndian(recordData.AsSpan(FIRST_ATTRIBUTE_OFFSET, 2));
            while (attributeOffset + 16 <= recordData.Length)
            {
                var attrType = BinaryPrimitives.ReadUInt32LittleEndian(recordData.AsSpan(attributeOffset, 4));
                if (attrType == ATTR_END)
                    break;

                var attrLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(recordData.AsSpan(attributeOffset + 4, 4));
                if (attrLength < 16 || attrLength > recordData.Length - attributeOffset)
                    return; // Damaged record, skip

                var attribute = recordData.AsSpan(attributeOffset, attrLength);
                var isNonResident = (attribute[8] & ATTR_NON_RESIDENT_FLAG) != 0;

                if (isNonResident)
                {
                    var runOffset = BinaryPrimitives.ReadUInt16LittleEndian(attribute.Slice(0x20, 2));
                    // 0x10: the position in the file (VCN) of the first run
                    var vcn = BinaryPrimitives.ReadInt64LittleEndian(attribute.Slice(0x10, 8));
                    foreach (var (startCluster, clusterCount) in NtfsBitmap.ParseDataRuns(attribute, runOffset))
                    {
                        if (startCluster != 0)
                            runs.Add((attrType == ATTR_INDEX_ALLOCATION, startCluster, clusterCount, vcn));
                        vcn += clusterCount;
                    }
                }
                else if (attrType == ATTR_STANDARD_INFORMATION || attrType == ATTR_FILE_NAME)
                {
                    var valueLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(attribute.Slice(0x10, 4));
                    var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(attribute.Slice(0x14, 2));
                    var value = attribute.Slice(valueOffset, valueLength);

                    if (attrType == ATTR_STANDARD_INFORMATION)
                    {
                        // 0x08: data modification time, 0x10: MFT change time
                        var modified = ParseFileTime(BinaryPrimitives.ReadInt64LittleEndian(value.Slice(0x08, 8)));
                        var changed = ParseFileTime(BinaryPrimitives.ReadInt64LittleEndian(value.Slice(0x10, 8)));
                        timestamp = modified > changed ? modified : changed;
                    }
                    else
                    {
                        // 0x00: reference to the parent directory
                        var parent = (long)(BinaryPrimitives.ReadUInt64LittleEndian(value.Slice(0, 8)) & FILE_REFERENCE_RECORD_MASK);
                        parents.Add(parent);

                        if (CollectSkippedSystemFiles)
                        {
                            // 0x40: name length in characters, 0x42: UTF-16 name
                            var name = System.Text.Encoding.Unicode.GetString(value.Slice(0x42, value[0x40] * 2));
                            if (parent == ROOT_DIRECTORY_RECORD_NUMBER && name.Equals(SYSTEM_VOLUME_INFORMATION, StringComparison.OrdinalIgnoreCase))
                                m_systemVolumeInformationRecord = owner;
                            else if (parent == ROOT_DIRECTORY_RECORD_NUMBER && RootSystemFileNames.Contains(name))
                                m_rootSystemFileRecords.Add(owner);
                            // Diff area files are named "{guid}" + suffix. The VSS catalog is named just the
                            // suffix and stays in the backup, so shadow copies still work after a restore.
                            else if (name.Length > SHADOW_STORAGE_SUFFIX.Length && name.EndsWith(SHADOW_STORAGE_SUFFIX, StringComparison.OrdinalIgnoreCase))
                                m_shadowStorageCandidates.Add((owner, parent));
                        }
                    }
                }

                attributeOffset += attrLength;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return; // Damaged record, skip
        }

        if (baseRecord == 0)
        {
            if (timestamp.HasValue)
                m_recordTimestamps[recordNumber] = timestamp.Value;
        }
        else
        {
            m_extensionBaseRecords[recordNumber] = baseRecord;
        }

        foreach (var parent in parents)
            if (parent != owner)
                m_parentLinks.Add((owner, parent));

        foreach (var (isIndex, startCluster, clusterCount, firstVcn) in runs)
            m_attributeRuns.Add((recordNumber, isIndex, startCluster, clusterCount, firstVcn));
    }

    /// <summary>
    /// Builds the runs of the allocated clusters from the collected record information.
    /// </summary>
    private void BuildClusterRuns()
    {
        var firstParent = new Dictionary<long, long>();
        foreach (var (record, parent) in m_parentLinks)
            firstParent.TryAdd(record, parent);

        var belowExtend = new Dictionary<long, bool>();
        var effectiveTimestamps = new Dictionary<long, DateTime>();

        // The newest timestamp and the combined state of the children of each directory
        var children = new Dictionary<long, (DateTime Newest, ulong State)>();
        foreach (var (record, parent) in m_parentLinks)
        {
            var timestamp = GetEffectiveTimestamp(record, firstParent, belowExtend, effectiveTimestamps);
            var (newest, state) = children.GetValueOrDefault(parent);
            children[parent] = (timestamp > newest ? timestamp : newest, unchecked(state + ClusterState.Mix((ulong)record, (ulong)timestamp.Ticks)));
        }

        var skippedRecords = new HashSet<long>(m_rootSystemFileRecords);
        foreach (var (record, parent) in m_shadowStorageCandidates)
            if (parent == m_systemVolumeInformationRecord)
                skippedRecords.Add(record);

        var skippedRuns = new List<(long startCluster, long clusterCount)>();

        foreach (var (record, isIndex, startCluster, clusterCount, firstVcn) in m_attributeRuns)
        {
            // Extension records belong to their base record
            var owner = m_extensionBaseRecords.TryGetValue(record, out var baseRecord) ? baseRecord : record;

            if (skippedRecords.Contains(owner))
            {
                skippedRuns.Add((startCluster, clusterCount));
                continue;
            }
            var timestamp = GetEffectiveTimestamp(owner, firstParent, belowExtend, effectiveTimestamps);

            // The content of a cluster is given by the file, its last change, and the position in the file,
            // which has the same distance to the cluster number in the whole run
            var state = ClusterState.Mix((ulong)owner, (ulong)timestamp.Ticks);
            state = ClusterState.Mix(unchecked((ulong)(startCluster - firstVcn)), state);

            // Directory indexes also contain duplicated information about the children
            if (isIndex && children.TryGetValue(owner, out var child))
            {
                state = unchecked(state + child.State);
                if (child.Newest > timestamp)
                    timestamp = child.Newest;
            }

            m_clusterRuns.Add(new ClusterRun(startCluster, clusterCount, timestamp, state));
        }

        m_skippedRuns = MergeRuns(skippedRuns);
    }

    /// <summary>
    /// Sorts cluster runs and merges overlapping or adjacent ones.
    /// </summary>
    /// <param name="runs">The runs to merge.</param>
    /// <returns>The sorted, non-overlapping runs.</returns>
    private static List<(long startCluster, long clusterCount)> MergeRuns(List<(long startCluster, long clusterCount)> runs)
    {
        runs.Sort((a, b) => a.startCluster.CompareTo(b.startCluster));
        var merged = new List<(long startCluster, long clusterCount)>();
        foreach (var (start, count) in runs)
        {
            if (merged.Count > 0 && start <= merged[^1].startCluster + merged[^1].clusterCount)
            {
                var (lastStart, lastCount) = merged[^1];
                merged[^1] = (lastStart, Math.Max(lastCount, start + count - lastStart));
            }
            else
            {
                merged.Add((start, count));
            }
        }

        return merged;
    }

    /// <summary>
    /// Gets the timestamp to use for the clusters of a base record.
    /// </summary>
    /// <param name="record">The base record number.</param>
    /// <param name="firstParent">The parent directory of each record.</param>
    /// <param name="belowExtend">Cache of records known to be (or not to be) below $Extend.</param>
    /// <param name="effectiveTimestamps">Cache of already computed timestamps.</param>
    /// <returns>The timestamp, or the current time if the record content is not reflected by its timestamps.</returns>
    private DateTime GetEffectiveTimestamp(long record, Dictionary<long, long> firstParent, Dictionary<long, bool> belowExtend, Dictionary<long, DateTime> effectiveTimestamps)
    {
        if (effectiveTimestamps.TryGetValue(record, out var cached))
            return cached;

        DateTime result;
        if (record < SYSTEM_METAFILE_COUNT || IsBelowExtend(record, firstParent, belowExtend))
            result = m_now; // Metafiles do not update their timestamps
        else if (m_recordTimestamps.TryGetValue(record, out var timestamp))
            result = timestamp;
        else
            result = m_now; // Unknown or damaged base record

        effectiveTimestamps[record] = result;
        return result;
    }

    /// <summary>
    /// Checks whether a record is stored below the $Extend directory.
    /// </summary>
    /// <param name="record">The record number.</param>
    /// <param name="firstParent">The parent directory of each record.</param>
    /// <param name="cache">Cache of already resolved records.</param>
    /// <returns><c>true</c> if the record is below $Extend.</returns>
    private static bool IsBelowExtend(long record, Dictionary<long, long> firstParent, Dictionary<long, bool> cache)
    {
        var path = new List<long>();
        var result = false;
        var current = record;
        for (var depth = 0; depth < MAX_PARENT_DEPTH; depth++)
        {
            if (cache.TryGetValue(current, out var cached))
            {
                result = cached;
                break;
            }

            if (current == EXTEND_RECORD_NUMBER)
            {
                result = true;
                break;
            }

            if (current == ROOT_DIRECTORY_RECORD_NUMBER || !firstParent.TryGetValue(current, out var parent))
                break;

            path.Add(current);
            current = parent;
        }

        foreach (var visited in path)
            cache[visited] = result;

        return result;
    }

    /// <summary>
    /// Calculates the total number of MFT records from the data runs.
    /// </summary>
    /// <param name="dataRuns">The data runs describing the MFT extent.</param>
    /// <returns>The total number of MFT records.</returns>
    private long CalculateTotalMftRecords(List<(long startCluster, long clusterCount)> dataRuns)
    {
        var totalClusters = 0L;
        foreach (var (_, clusterCount) in dataRuns)
            totalClusters += clusterCount;

        return totalClusters * m_bootSector.ClusterSize / m_bootSector.MftRecordSize;
    }

    /// <summary>
    /// Extracts the data runs of the first non-resident $DATA attribute of an MFT record.
    /// Used for MFT record 0 to determine the extent of the MFT.
    /// </summary>
    /// <param name="recordData">The MFT record data.</param>
    /// <returns>List of (startCluster, clusterCount) tuples.</returns>
    private static List<(long startCluster, long clusterCount)> GetDataRunsFromRecord(byte[] recordData)
    {
        var attributeOffset = (int)BinaryPrimitives.ReadUInt16LittleEndian(recordData.AsSpan(FIRST_ATTRIBUTE_OFFSET, 2));
        while (attributeOffset + 16 <= recordData.Length)
        {
            var attrType = BinaryPrimitives.ReadUInt32LittleEndian(recordData.AsSpan(attributeOffset, 4));
            if (attrType == ATTR_END)
                break;

            var attrLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(recordData.AsSpan(attributeOffset + 4, 4));
            if (attrLength < 16 || attrLength > recordData.Length - attributeOffset)
                break;

            if (attrType == ATTR_DATA)
            {
                if ((recordData[attributeOffset + 8] & ATTR_NON_RESIDENT_FLAG) == 0)
                    return []; // Resident $DATA - no clusters allocated

                var runOffset = BinaryPrimitives.ReadUInt16LittleEndian(recordData.AsSpan(attributeOffset + 0x20, 2));
                return NtfsBitmap.ParseDataRuns(recordData.AsSpan(attributeOffset, attrLength), runOffset);
            }

            attributeOffset += attrLength;
        }

        // No $DATA attribute found
        return [];
    }

    /// <summary>
    /// Marks the MFT records of the system metafiles (records 0-23) with the current timestamp.
    /// </summary>
    private void MarkSystemMetafilesWithCurrentTimestamp()
    {
        for (var recordNumber = 0L; recordNumber < SYSTEM_METAFILE_COUNT && recordNumber < m_bitmap.TotalClusters; recordNumber++)
        {
            var recordCluster = (m_bootSector.MftByteOffset + recordNumber * m_bootSector.MftRecordSize) / m_bootSector.ClusterSize;

            if (recordCluster >= 0 && recordCluster < m_bitmap.TotalClusters)
                m_clusterRuns.Add(new ClusterRun(recordCluster, 1, m_now, 0));
        }
    }
}
