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
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem.Xfs;

/// <summary>
/// Finds out if an XFS filesystem was unmounted. The superblock does not tell this: the last record in the log does.
/// </summary>
internal static class XfsLog
{
    private const int SectorSize = 512;
    private const uint RecordMagic = 0xFEEDBABE;
    private const int Version2 = 2;
    /// <summary>The space for the records that one sector of the header describes.</summary>
    private const int HeaderCoverage = 32 * 1024;
    private const byte UnmountFlag = 0x20;
    /// <summary>A record has at most 256 KiB, with the header before it.</summary>
    private const int MaxRecordSectors = 256 * 1024 / SectorSize + 8;
    /// <summary>The number of places that are read together, as every read of the backup is slow.</summary>
    private const int Probes = 16;

    /// <summary>
    /// Checks if the last record of the log is the one that is written when the filesystem is unmounted.
    /// </summary>
    /// <param name="reader">Reads the partition.</param>
    /// <param name="superblock">The superblock.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True if the filesystem was unmounted. False if it was not, or if this is not known.</returns>
    public static async Task<bool> WasUnmountedAsync(PartitionBlockReader reader, XfsSuperblock superblock, CancellationToken cancellationToken)
    {
        var position = superblock.LogStart > 0 ? superblock.GetBlockPosition(superblock.LogStart) : -1;
        if (position < 0 || superblock.LogBlocks <= 0 || position + superblock.LogBlocks > superblock.BlockCount)
            return false;

        var start = position * superblock.BlockSize;
        var sectors = superblock.LogBlocks * superblock.BlockSize / SectorSize;

        async Task<uint[]> ReadCyclesAsync(params long[] numbers)
        {
            var addresses = new SortedSet<long>();
            foreach (var number in numbers)
                reader.AddBlocks(addresses, start + number * SectorSize, SectorSize);
            await reader.FetchAsync(addresses, cancellationToken).ConfigureAwait(false);

            var result = new uint[numbers.Length];
            for (var i = 0; i < numbers.Length; i++)
            {
                // Each sector starts with the number of the cycle, except for the header of a record, which has it after the signature
                var data = await reader.ReadAsync(start + numbers[i] * SectorSize, 8, cancellationToken).ConfigureAwait(false);
                var first = BinaryPrimitives.ReadUInt32BigEndian(data);
                result[i] = first == RecordMagic ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4)) : first;
            }
            return result;
        }

        // The log is written in a circle, so the cycle changes where the last record ends
        var ends = await ReadCyclesAsync(0, sectors - 1).ConfigureAwait(false);
        if (ends[0] == 0)
            return ends[1] == 0; // Nothing was written yet
        var head = sectors;
        if (ends[1] != ends[0])
        {
            // The sector at low is always in the new cycle, and the one at head is not
            var low = 0L;
            head = sectors - 1;
            while (head - low > 1)
            {
                var step = Math.Max(1, (head - low) / (Probes + 1));
                var probes = new List<long>();
                for (var i = low + step; i < head && probes.Count < Probes; i += step)
                    probes.Add(i);
                var cycles = await ReadCyclesAsync([.. probes]).ConfigureAwait(false);
                var changed = Array.FindIndex(cycles, x => x != ends[0]);
                if (changed >= 0)
                    head = probes[changed];
                if (changed != 0)
                    low = probes[changed < 0 ? ^1 : changed - 1];
            }
        }

        // Find the header of the last record, which can be before the end of the log if the log starts again
        var count = (int)Math.Min(MaxRecordSectors, sectors);
        var before = (int)Math.Min(count, head);
        var records = new byte[count * SectorSize];
        (await reader.ReadAsync(start + (head - before) * SectorSize, before * SectorSize, cancellationToken).ConfigureAwait(false)).CopyTo(records, (count - before) * SectorSize);
        if (before < count)
            (await reader.ReadAsync(start + (sectors - (count - before)) * SectorSize, (count - before) * SectorSize, cancellationToken).ConfigureAwait(false)).CopyTo(records, 0);

        for (var i = count - 1; i >= 0; i--)
        {
            var header = records.AsSpan(i * SectorSize, SectorSize);
            if (BinaryPrimitives.ReadUInt32BigEndian(header) != RecordMagic)
                continue;

            var length = BinaryPrimitives.ReadUInt32BigEndian(header[12..]);
            var bufferSize = BinaryPrimitives.ReadUInt32BigEndian(header[320..]);
            var headerSectors = (BinaryPrimitives.ReadUInt32BigEndian(header[8..]) & Version2) != 0 && bufferSize > HeaderCoverage
                ? (bufferSize + (long)HeaderCoverage - 1) / HeaderCoverage
                : 1;
            var data = i + headerSectors;
            // The record has one operation, and nothing is written after it
            return BinaryPrimitives.ReadUInt32BigEndian(header[40..]) == 1
                && data < count
                && data + (length + (long)SectorSize - 1) / SectorSize == count
                && (records[(int)data * SectorSize + 9] & UnmountFlag) != 0;
        }
        return false;
    }
}
