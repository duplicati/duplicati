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

namespace Duplicati.Library.SourceProvider.DiskImage.Filesystem;

/// <summary>
/// Combines the state of the clusters in a block with the timestamp of the block
/// </summary>
internal static class ClusterState
{
    /// <summary>
    /// The part of the timestamp that holds the state. FAT32 stores write times in steps of two seconds.
    /// </summary>
    private static readonly TimeSpan s_stateRange = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Mixes the number and the state of a cluster, so the sum over the clusters of a block
    /// changes when a cluster gets another state or the states of two clusters are swapped.
    /// </summary>
    /// <param name="cluster">The cluster number.</param>
    /// <param name="state">The state of the cluster.</param>
    /// <returns>The mixed value.</returns>
    public static ulong Mix(ulong cluster, ulong state)
    {
        unchecked
        {
            // The finalizer of SplitMix64
            var value = state + cluster * 0x9E3779B97F4A7C15UL;
            value = (value ^ (value >> 30)) * 0xBF58476D1CE4E5B9UL;
            value = (value ^ (value >> 27)) * 0x94D049BB133111EBUL;
            return value ^ (value >> 31);
        }
    }

    /// <summary>
    /// Gets the timestamp of a block that holds data. The backup reads a block again when its timestamp is not
    /// the same as in the previous backup. The newest time in the block is not enough for that: a file can be
    /// changed or deleted, or replaced by a copy with an older time, next to a file with a newer time, and FAT32
    /// does not change the time of a directory when a file in it is rewritten. The state of the block is
    /// therefore added to the newest time, as less than two seconds.
    /// </summary>
    /// <param name="newestTime">The newest time in the block.</param>
    /// <param name="state">The combined state of the clusters in the block.</param>
    /// <returns>The timestamp of the block.</returns>
    public static DateTime GetBlockTimestamp(DateTime newestTime, ulong state)
        // NTFS can store times up to the last DateTime
        => new(Math.Min(newestTime.Ticks, DateTime.MaxValue.Ticks - s_stateRange.Ticks) + (long)(state % (ulong)s_stateRange.Ticks), newestTime.Kind);
}
