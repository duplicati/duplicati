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

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Lvm;

/// <summary>
/// A range of a physical volume that is used by a logical volume, in bytes.
/// </summary>
/// <param name="Start">The offset in the physical volume.</param>
/// <param name="Length">The length.</param>
internal readonly record struct LvmRange(long Start, long Length);

/// <summary>
/// A logical volume.
/// </summary>
/// <param name="Name">The name.</param>
/// <param name="Ranges">The ranges of the physical volume that hold the volume, in the order of its content.</param>
/// <param name="IsPlain">Whether the ranges hold exactly the content of the volume, and nothing else uses it.</param>
internal sealed record LvmLogicalVolume(string Name, IReadOnlyList<LvmRange> Ranges, bool IsPlain)
{
    /// <summary>
    /// The size of the volume.
    /// </summary>
    public long Size => Ranges.Sum(x => x.Length);

    /// <summary>
    /// Finds the parts of the physical volume that hold a range of the volume.
    /// </summary>
    /// <param name="start">The offset of the first byte.</param>
    /// <param name="end">The offset after the last byte.</param>
    /// <returns>The parts.</returns>
    public IEnumerable<LvmRange> Map(long start, long end)
    {
        var position = 0L;
        foreach (var range in Ranges)
        {
            var from = Math.Max(start, position);
            var to = Math.Min(end, position + range.Length);
            if (from < to)
                yield return new LvmRange(range.Start + from - position, to - from);
            position += range.Length;
        }
    }
}

/// <summary>
/// The layout of an LVM physical volume that holds all of its volume group.
/// </summary>
/// <param name="VolumeGroup">The name of the volume group.</param>
/// <param name="DataStart">The offset of the space for the logical volumes.</param>
/// <param name="DataEnd">The end of the space for the logical volumes.</param>
/// <param name="Volumes">The logical volumes.</param>
internal sealed record LvmPhysicalVolume(string VolumeGroup, long DataStart, long DataEnd, IReadOnlyList<LvmLogicalVolume> Volumes)
{
    /// <summary>
    /// The size of the area that can hold the label.
    /// </summary>
    internal const int LabelAreaSize = 2048;

    private const int SectorSize = 512;

    /// <summary>
    /// The size of the header of a metadata area. The text is stored after it.
    /// </summary>
    private const int MetadataHeaderSize = 512;

    /// <summary>
    /// The largest metadata text that is read. The usual area has 1 MiB for it.
    /// </summary>
    private const long MaxMetadataSize = 64 * 1024 * 1024;

    /// <summary>
    /// Checks if a partition is an LVM physical volume.
    /// </summary>
    /// <param name="data">The first bytes of the partition.</param>
    /// <returns>True if it has a valid label.</returns>
    public static bool HasLabel(ReadOnlySpan<byte> data) => FindLabel(data) >= 0;

    /// <summary>
    /// Finds the position of the label, or -1.
    /// </summary>
    private static int FindLabel(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i < LabelAreaSize; i += SectorSize)
        {
            var sector = data.Slice(i, SectorSize);
            if (sector.StartsWith("LABELONE"u8)
                && sector[24..].StartsWith("LVM2 001"u8)
                && BinaryPrimitives.ReadUInt64LittleEndian(sector[8..]) == (ulong)(i / SectorSize)
                && BinaryPrimitives.ReadUInt32LittleEndian(sector[16..]) == Checksum(sector[20..]))
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Reads the layout of a physical volume.
    /// </summary>
    /// <param name="read">Reads the partition.</param>
    /// <param name="size">The size of the partition.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The layout.</returns>
    /// <exception cref="InvalidDataException">The layout is damaged or not supported. The message has the reason.</exception>
    public static async Task<LvmPhysicalVolume> ReadAsync(VolumeReader read, long size, CancellationToken cancellationToken)
    {
        var start = await read(0, LabelAreaSize, cancellationToken).ConfigureAwait(false);
        var label = FindLabel(start);
        if (label < 0)
            throw new InvalidDataException("it has no valid label");

        // The other sectors are cleared when the physical volume is made
        if (start.AsSpan(0, label).ContainsAnyExcept((byte)0) || start.AsSpan(label + SectorSize).ContainsAnyExcept((byte)0))
            throw new InvalidDataException("there is other data next to its label");

        var (id, deviceSize, data, areas) = ParseHeader(start.AsSpan(label, SectorSize));
        if (deviceSize > size || data.Offset < LabelAreaSize || data.Offset >= deviceSize
            || data.Length < 0 || data.Length > deviceSize - data.Offset)
            throw Damaged();

        var copies = new Dictionary<long, byte[]>();
        Dictionary<string, object>? newest = null;
        var newestSeqno = -1L;
        var previousEnd = (long)LabelAreaSize;
        foreach (var (offset, length) in areas.OrderBy(x => x.Offset))
        {
            if (offset < previousEnd || length <= MetadataHeaderSize || offset > deviceSize - length)
                throw Damaged();
            previousEnd = offset + length;
            var text = await ReadMetadataAsync(read, offset, length, cancellationToken).ConfigureAwait(false);
            if (text == null)
                continue;

            var metadata = LvmConfigParser.Parse(Encoding.UTF8.GetString(text));
            var seqno = GetNumber(GetGroup(metadata).Group, "seqno");
            if (seqno < 0 || (copies.TryGetValue(seqno, out var other) && !text.AsSpan().SequenceEqual(other)))
                throw new InvalidDataException("its metadata copies disagree");
            copies[seqno] = text;
            if (seqno > newestSeqno)
            {
                newest = metadata;
                newestSeqno = seqno;
            }
        }

        var volume = Parse(newest ?? throw new InvalidDataException("it has no metadata of a volume group"), id, deviceSize);
        if (volume.DataStart != data.Offset || (data.Length != 0 && volume.DataEnd > data.Offset + data.Length)
            || areas.Any(x => x.Offset < volume.DataEnd && volume.DataStart < x.Offset + x.Length))
            throw Damaged();
        return volume;
    }

    /// <summary>
    /// Reads the identifier of the physical volume and the places of its metadata.
    /// </summary>
    private static (string Id, long Size, (long Offset, long Length) Data, List<(long Offset, long Length)> Areas) ParseHeader(ReadOnlySpan<byte> sector)
    {
        var position = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(sector[20..]), SectorSize);
        if (position < 32 || position + 40 > SectorSize)
            throw new InvalidDataException("its header is damaged");
        var id = Encoding.ASCII.GetString(sector.Slice(position, 32));
        var size = BinaryPrimitives.ReadInt64LittleEndian(sector[(position + 32)..]);
        position += 40;

        // A list of the data areas, and then one of the metadata areas. Each ends with an empty entry.
        var data = new List<(long, long)>();
        var areas = new List<(long, long)>();
        for (var list = 0; list < 2; position += 16)
        {
            if (position + 16 > SectorSize)
                throw new InvalidDataException("its header is damaged");
            var offset = BinaryPrimitives.ReadInt64LittleEndian(sector[position..]);
            var length = BinaryPrimitives.ReadInt64LittleEndian(sector[(position + 8)..]);
            if (offset == 0)
            {
                if (length != 0)
                    throw Damaged();
                list++;
            }
            else
                (list == 0 ? data : areas).Add((offset, length));
        }
        if (data.Count != 1)
            throw Damaged();
        return (id, size, data[0], areas);
    }

    /// <summary>
    /// Reads a metadata area.
    /// </summary>
    /// <returns>The metadata, or null if the area is not in use.</returns>
    private static async Task<byte[]?> ReadMetadataAsync(VolumeReader read, long offset, long length, CancellationToken cancellationToken)
    {
        var header = await read(offset, MetadataHeaderSize, cancellationToken).ConfigureAwait(false);
        if (!header.AsSpan(4).StartsWith(" LVM2 x[5A%r0N*>"u8)
            || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20)) != 1
            || BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(24)) != offset
            || BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(32)) != length
            || BinaryPrimitives.ReadUInt32LittleEndian(header) != Checksum(header.AsSpan(4)))
            throw new InvalidDataException("a header of its metadata is damaged");

        var textOffset = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(40));
        var textLength = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(48));
        var checksum = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(56));
        var ignored = (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(60)) & 1) != 0;
        if (textOffset == 0 || ignored)
            return null;
        if (textOffset < MetadataHeaderSize || textOffset >= length || textLength <= 0 || textLength > Math.Min(length - MetadataHeaderSize, MaxMetadataSize))
            throw new InvalidDataException("a header of its metadata is damaged");

        // The area is used in a circle, so the text can continue after the header
        var first = (int)Math.Min(textLength, length - textOffset);
        var text = await read(offset + textOffset, first, cancellationToken).ConfigureAwait(false);
        if (first < textLength)
            text = [.. text, .. await read(offset + MetadataHeaderSize, (int)textLength - first, cancellationToken).ConfigureAwait(false)];
        if (Checksum(text) != checksum)
            throw new InvalidDataException("the checksum of its metadata does not match");

        return text;
    }

    /// <summary>
    /// Finds the logical volumes in the metadata.
    /// </summary>
    private static LvmPhysicalVolume Parse(Dictionary<string, object> metadata, string id, long size)
    {
        var (groupName, group) = GetGroup(metadata);
        var physicalVolumes = GetSection(group, "physical_volumes");
        if (physicalVolumes.Count != 1)
            throw new InvalidDataException("its volume group has more than one physical volume");

        var (physicalName, physicalValue) = physicalVolumes.Single();
        var physical = physicalValue as Dictionary<string, object> ?? throw Damaged();
        if (GetText(physical, "id").Replace("-", "") != id)
            throw new InvalidDataException("its metadata is for another physical volume");

        long dataStart, dataEnd, extentSize, extents;
        try
        {
            checked
            {
                extentSize = GetNumber(group, "extent_size") * SectorSize;
                extents = GetNumber(physical, "pe_count");
                dataStart = GetNumber(physical, "pe_start") * SectorSize;
                dataEnd = dataStart + extents * extentSize;
            }
        }
        catch (OverflowException)
        {
            throw Damaged();
        }
        if (GetNumber(physical, "dev_size") != size / SectorSize
            || extentSize <= 0 || dataStart <= 0 || extents < 0 || dataEnd > size)
            throw Damaged();

        var volumes = group.ContainsKey("logical_volumes") ? GetSection(group, "logical_volumes") : [];
        var segments = volumes.ToDictionary(x => x.Key, x => GetSegments(x.Value as Dictionary<string, object> ?? throw Damaged()));

        var result = new List<LvmLogicalVolume>();
        foreach (var (name, volumeSegments) in segments)
        {
            var isPlain = GetTexts(GetValue((Dictionary<string, object>)volumes[name], "status")).Contains("VISIBLE");
            var ranges = new List<LvmRange>();
            var position = 0L;
            foreach (var segment in volumeSegments.OrderBy(x => GetNumber(x, "start_extent")))
            {
                var count = GetNumber(segment, "extent_count");
                if (count <= 0 || count > extents || GetNumber(segment, "start_extent") != position)
                    throw Damaged();
                position += count;

                if (GetText(segment, "type") != "striped")
                    throw new InvalidDataException($"the type of its volume {name} is not supported");

                var stripes = GetValue(segment, "stripes") as List<object> ?? throw Damaged();
                if (stripes.Count == 0 || stripes.Count % 2 != 0)
                    throw Damaged();
                if (stripes.Count != 2)
                    throw new InvalidDataException($"its volume {name} is striped");
                if (GetNumber(segment, "stripe_count") != 1 || stripes[0] as string != physicalName)
                    throw Damaged();

                var first = stripes[1] is long value ? value : throw Damaged();
                if (first < 0 || first > extents - count)
                    throw Damaged();
                ranges.Add(new LvmRange(dataStart + first * extentSize, count * extentSize));
            }
            result.Add(new LvmLogicalVolume(name, ranges, isPlain && ranges.Count > 0));
        }

        // No space can belong to two volumes
        var end = dataStart;
        foreach (var range in result.SelectMany(x => x.Ranges).OrderBy(x => x.Start))
        {
            if (range.Start < end)
                throw Damaged();
            end = range.Start + range.Length;
        }

        return new LvmPhysicalVolume(groupName, dataStart, dataEnd, result);
    }

    private static List<Dictionary<string, object>> GetSegments(Dictionary<string, object> volume)
    {
        var result = volume.Where(x => x.Key.StartsWith("segment", StringComparison.Ordinal)).Select(x => x.Value).OfType<Dictionary<string, object>>().ToList();
        return result.Count == GetNumber(volume, "segment_count") ? result : throw Damaged();
    }

    /// <summary>
    /// Finds the volume group, which is the only section at the top level.
    /// </summary>
    private static (string Name, Dictionary<string, object> Group) GetGroup(Dictionary<string, object> metadata)
    {
        var sections = metadata.Where(x => x.Value is Dictionary<string, object>).ToList();
        return sections.Count == 1 ? (sections[0].Key, (Dictionary<string, object>)sections[0].Value) : throw Damaged();
    }

    private static object GetValue(Dictionary<string, object> section, string name) => section.GetValueOrDefault(name) ?? throw Damaged();
    private static Dictionary<string, object> GetSection(Dictionary<string, object> section, string name) => GetValue(section, name) as Dictionary<string, object> ?? throw Damaged();
    private static string GetText(Dictionary<string, object> section, string name) => GetValue(section, name) as string ?? throw Damaged();
    private static long GetNumber(Dictionary<string, object> section, string name) => GetValue(section, name) is long number ? number : throw Damaged();

    /// <summary>
    /// Finds all texts in a value.
    /// </summary>
    private static IEnumerable<string> GetTexts(object value) => value switch
    {
        string text => [text],
        List<object> list => list.SelectMany(GetTexts),
        Dictionary<string, object> section => section.Values.SelectMany(GetTexts),
        _ => []
    };

    private static InvalidDataException Damaged() => new("its metadata is damaged");

    /// <summary>
    /// Computes the checksum of LVM: a CRC-32 with its own start value that is not inverted at the end.
    /// </summary>
    internal static uint Checksum(ReadOnlySpan<byte> data)
    {
        var crc = 0xF597A6CFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var i = 0; i < 8; i++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0);
        }
        return crc;
    }
}
