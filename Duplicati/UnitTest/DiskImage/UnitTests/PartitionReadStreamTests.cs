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

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest.DiskImage.UnitTests;

[TestFixture]
[Category("DiskImageUnit")]
public class PartitionReadStreamTests
{
    private sealed class ShortReadFakeRawDisk : IRawDisk
    {
        private readonly byte[] _backing;
        private readonly Queue<int> _chunkSizes;
        private readonly Exception? _exceptionOnRead;

        public ShortReadFakeRawDisk(byte[] backing, IEnumerable<int>? chunkSizes = null, Exception? exceptionOnRead = null)
        {
            _backing = backing;
            _chunkSizes = chunkSizes != null ? new Queue<int>(chunkSizes) : new Queue<int>();
            _exceptionOnRead = exceptionOnRead;
        }

        public static string Prefix => "fake://";
        public static IAsyncEnumerable<PhysicalDriveInfo> ListPhysicalDrivesAsync(CancellationToken cancellationToken)
            => AsyncEnumerable.Empty<PhysicalDriveInfo>();

        public string DevicePath => "fake://disk0";
        public long Size => _backing.Length;
        public int SectorSize => 512;
        public long Sectors => _backing.Length / 512;
        public bool IsWriteable => false;

        public Task<string?> InitializeAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string?> InitializeAsync(bool enableWrite, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<bool> AutoUnmountAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> FinalizeAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<Stream> ReadSectorsAsync(long startSector, int sectorCount, CancellationToken cancellationToken)
            => ReadBytesAsync(startSector * SectorSize, sectorCount * SectorSize, cancellationToken);

        public async Task<Stream> ReadBytesAsync(long offset, int length, CancellationToken cancellationToken)
        {
            var buf = new byte[length];
            var read = await ReadBytesAsync(offset, buf, cancellationToken).ConfigureAwait(false);
            return new MemoryStream(buf, 0, read);
        }

        public Task<int> ReadBytesAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_exceptionOnRead != null)
                throw _exceptionOnRead;

            if (offset >= _backing.Length || destination.Length == 0)
                return Task.FromResult(0);

            var available = (int)Math.Min(destination.Length, _backing.Length - offset);
            if (_chunkSizes.Count > 0)
                available = Math.Min(available, _chunkSizes.Dequeue());

            _backing.AsSpan((int)offset, available).CopyTo(destination.Span);
            return Task.FromResult(available);
        }

        public Task<int> WriteSectorsAsync(long startSector, byte[] data, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, byte[] data, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static byte[] CreateSequentialDisk(int size)
    {
        var data = new byte[size];
        for (int i = 0; i < size; i++)
            data[i] = (byte)(i % 251);
        return data;
    }

    [Test]
    public async Task ReadAsync_ShortReads_AdvancesPositionAndReadExactlyAsyncReturnsDistinctData()
    {
        var diskData = CreateSequentialDisk(1024);
        const long startOffset = 100;
        const long partitionLength = 64;
        var disk = new ShortReadFakeRawDisk(diskData, [10, 17, 7, 30]);

        using var stream = new PartitionReadStream(disk, startOffset, partitionLength);
        var actual = new byte[partitionLength];
        await stream.ReadExactlyAsync(actual, CancellationToken.None);

        Assert.AreEqual(partitionLength, stream.Position);
        Assert.AreEqual(diskData.AsSpan((int)startOffset, (int)partitionLength).ToArray(), actual);
        // Subsequent read at EOF returns 0 and keeps position at Length
        Assert.AreEqual(0, await stream.ReadAsync(new byte[8], 0, 8, CancellationToken.None));
        Assert.AreEqual(partitionLength, stream.Position);
    }

    [Test]
    public void Read_SyncShortReads_AdvancesPositionAndEnforcesPartitionBound()
    {
        var diskData = CreateSequentialDisk(1024);
        const long startOffset = 200;
        const long partitionLength = 25;
        var disk = new ShortReadFakeRawDisk(diskData, [5, 8, 12]);

        using var stream = new PartitionReadStream(disk, startOffset, partitionLength);
        var buf = new byte[40];

        var r1 = stream.Read(buf, 0, 40);
        Assert.AreEqual(5, r1);
        Assert.AreEqual(5, stream.Position);

        var r2 = stream.Read(buf, 5, 35);
        Assert.AreEqual(8, r2);
        Assert.AreEqual(13, stream.Position);

        // Requesting 27 bytes when only 12 remain in partition must clamp to 12
        var r3 = stream.Read(buf, 13, 27);
        Assert.AreEqual(12, r3);
        Assert.AreEqual(partitionLength, stream.Position);
        Assert.AreEqual(diskData.AsSpan((int)startOffset, (int)partitionLength).ToArray(), buf[..(int)partitionLength]);

        // EOF
        Assert.AreEqual(0, stream.Read(buf, 0, 10));
        Assert.AreEqual(partitionLength, stream.Position);
    }

    [Test]
    public async Task Seek_AfterReads_UsesUpdatedPositionForSeekCurrent()
    {
        var diskData = CreateSequentialDisk(1024);
        var disk = new ShortReadFakeRawDisk(diskData, [10, 10]);

        using var stream = new PartitionReadStream(disk, 50, 100);
        var buf = new byte[10];
        Assert.AreEqual(10, await stream.ReadAsync(buf, 0, 10, CancellationToken.None));
        Assert.AreEqual(10, stream.Position);

        var nextPos = stream.Seek(5, SeekOrigin.Current);
        Assert.AreEqual(15, nextPos);
        Assert.AreEqual(10, await stream.ReadAsync(buf, 0, 10, CancellationToken.None));
        Assert.AreEqual(25, stream.Position);
        Assert.AreEqual(diskData.AsSpan(50 + 15, 10).ToArray(), buf);
    }

    [Test]
    public void ReadAsync_OnCancellationOrIOError_DoesNotAdvancePosition()
    {
        var diskData = CreateSequentialDisk(512);
        var ioDisk = new ShortReadFakeRawDisk(diskData, exceptionOnRead: new IOException("simulated read failure"));
        using (var stream = new PartitionReadStream(ioDisk, 0, 100))
        {
            stream.Seek(12, SeekOrigin.Begin);
            Assert.ThrowsAsync<IOException>(async () =>
            {
                var read = await stream.ReadAsync(new byte[16], 0, 16, CancellationToken.None);
                Assert.Fail($"Expected IOException, got {read} bytes.");
            });
            Assert.AreEqual(12, stream.Position);
        }

        var cancelDisk = new ShortReadFakeRawDisk(diskData);
        using (var stream = new PartitionReadStream(cancelDisk, 0, 100))
        {
            stream.Seek(20, SeekOrigin.Begin);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.ThrowsAsync<OperationCanceledException>(async () =>
            {
                var read = await stream.ReadAsync(new byte[16], 0, 16, cts.Token);
                Assert.Fail($"Expected OperationCanceledException, got {read} bytes.");
            });
            Assert.AreEqual(20, stream.Position);
        }
    }
}
