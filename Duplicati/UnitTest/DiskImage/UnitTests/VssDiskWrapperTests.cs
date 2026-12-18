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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest.DiskImage.UnitTests;

[TestFixture]
[Category("DiskImageUnit")]
[SupportedOSPlatform("windows")]
public class VssDiskWrapperTests
{
    private sealed class FakeRawDisk(byte[] data, int sectorSize) : IRawDisk
    {
        private volatile bool _disposed;
        public bool Disposed => _disposed;

        public static string Prefix => @"\\.\";
        public static IAsyncEnumerable<PhysicalDriveInfo> ListPhysicalDrivesAsync(CancellationToken cancellationToken)
            => AsyncEnumerable.Empty<PhysicalDriveInfo>();

        public string DevicePath => @"\\.\PhysicalDrive0";
        public long Size => data.Length;
        public int SectorSize => sectorSize;
        public long Sectors => data.Length / sectorSize;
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
            var available = (int)Math.Min(destination.Length, data.Length - offset);
            data.AsSpan((int)offset, available).CopyTo(destination.Span);
            return Task.FromResult(available);
        }

        public Task<int> WriteSectorsAsync(long startSector, byte[] writeData, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, byte[] writeData, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> WriteBytesAsync(long offset, ReadOnlyMemory<byte> writeData, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void Dispose() { _disposed = true; }
    }

    private sealed class FakeSnapshotHandle(
        byte[] volumeData,
        int requiredAlignment,
        Action<long>? onAfterSeek = null,
        Func<bool>? shouldFailSeek = null,
        Func<bool>? shouldFailRead = null) : VssDiskWrapper.ISnapshotHandle
    {
        private long _position;
        private int _lastError;
        private volatile bool _disposed;
        public bool Disposed => _disposed;
        public int MaxConcurrentCalls => _maxConcurrentCalls;
        private int _activeCalls;
        private int _maxConcurrentCalls;

        public bool Seek(long offset)
        {
            var active = Interlocked.Increment(ref _activeCalls);
            int prevMax;
            do { prevMax = _maxConcurrentCalls; } while (active > prevMax && Interlocked.CompareExchange(ref _maxConcurrentCalls, active, prevMax) != prevMax);

            var seekSucceeded = false;
            try
            {
                if (shouldFailSeek?.Invoke() == true)
                {
                    _lastError = 87;
                    return false;
                }

                if (offset % requiredAlignment != 0)
                {
                    _lastError = 87; // ERROR_INVALID_PARAMETER for unaligned FILE_FLAG_NO_BUFFERING
                    return false;
                }

                Interlocked.Exchange(ref _position, offset);
                onAfterSeek?.Invoke(offset);
                seekSucceeded = true;
                return true;
            }
            finally
            {
                if (!seekSucceeded)
                    Interlocked.Decrement(ref _activeCalls);
            }
        }

        public bool Read(IntPtr buffer, uint length, out uint bytesRead)
        {
            try
            {
                if (shouldFailRead?.Invoke() == true)
                {
                    _lastError = 23; // ERROR_CRC
                    bytesRead = 0;
                    return false;
                }

                if (length % requiredAlignment != 0 || ((nuint)buffer % (nuint)requiredAlignment) != 0)
                {
                    _lastError = 87; // ERROR_INVALID_PARAMETER for unaligned length or buffer pointer
                    bytesRead = 0;
                    return false;
                }

                var pos = Interlocked.Read(ref _position);
                var count = (int)Math.Min(length, Math.Max(0, volumeData.Length - pos));
                if (count > 0)
                    Marshal.Copy(volumeData, (int)pos, buffer, count);

                bytesRead = (uint)count;
                return true;
            }
            finally
            {
                Interlocked.Decrement(ref _activeCalls);
            }
        }

        public int GetLastError() => _lastError;

        public void Dispose()
        {
            _disposed = true;
        }
    }

    [Test]
    public async Task ConcurrentReadsOnSameVolume_AreSerializedAndNeverReturnWrongOffsetData()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("VssDiskWrapper is Windows-only.");
            return;
        }

        const int sectorSize = 512;
        var volumeData = new byte[sectorSize * 16];
        Array.Fill(volumeData, (byte)0xAA, 0, sectorSize * 4);
        Array.Fill(volumeData, (byte)0x55, sectorSize * 8, sectorSize * 4);

        var rawDisk = new FakeRawDisk(new byte[sectorSize * 32], sectorSize);
        // Sleep slightly after Seek to force interleaving if Seek+Read were not synchronized
        var handle = new FakeSnapshotHandle(volumeData, sectorSize, onAfterSeek: _ => Thread.Sleep(15));
        using var wrapper = new VssDiskWrapper(rawDisk, [(sectorSize * 4, sectorSize * 20, handle)]);

        var tasks = new List<Task>();
        for (int i = 0; i < 12; i++)
        {
            bool readFirst = (i % 2) == 0;
            tasks.Add(Task.Run(async () =>
            {
                var dest = new byte[sectorSize * 2];
                var offset = readFirst ? sectorSize * 4 : sectorSize * 12;
                var expectedByte = readFirst ? (byte)0xAA : (byte)0x55;

                var read = await wrapper.ReadBytesAsync(offset, dest, CancellationToken.None);
                Assert.AreEqual(dest.Length, read);
                Assert.IsTrue(dest.All(b => b == expectedByte), $"Expected all 0x{expectedByte:X2}, got 0x{dest[0]:X2}");
            }));
        }

        await Task.WhenAll(tasks);
        Assert.AreEqual(1, handle.MaxConcurrentCalls, "Seek+Read on the same snapshot handle must not overlap.");
    }

    [Test]
    public async Task ConcurrentReadsOnDifferentVolumes_RunInParallel()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("VssDiskWrapper is Windows-only.");
            return;
        }

        const int sectorSize = 512;
        var vol1Data = Enumerable.Repeat((byte)0x11, sectorSize * 4).ToArray();
        var vol2Data = Enumerable.Repeat((byte)0x22, sectorSize * 4).ToArray();

        using var bothEnteredSeek = new CountdownEvent(2);
        var parallelConfirmed = false;

        Action<long> waitForPeer = _ =>
        {
            bothEnteredSeek.Signal();
            if (bothEnteredSeek.Wait(TimeSpan.FromSeconds(3)))
                parallelConfirmed = true;
        };

        var rawDisk = new FakeRawDisk(new byte[sectorSize * 16], sectorSize);
        var handle1 = new FakeSnapshotHandle(vol1Data, sectorSize, onAfterSeek: waitForPeer);
        var handle2 = new FakeSnapshotHandle(vol2Data, sectorSize, onAfterSeek: waitForPeer);
        using var wrapper = new VssDiskWrapper(rawDisk, [
            (0, sectorSize * 4, handle1),
            (sectorSize * 4, sectorSize * 8, handle2)
        ]);

        var buf1 = new byte[sectorSize];
        var buf2 = new byte[sectorSize];
        await Task.WhenAll(
            wrapper.ReadBytesAsync(0, buf1, CancellationToken.None),
            wrapper.ReadBytesAsync(sectorSize * 4, buf2, CancellationToken.None));

        Assert.IsTrue(parallelConfirmed, "Reads on distinct snapshot volumes should execute concurrently.");
        Assert.IsTrue(buf1.All(b => b == 0x11));
        Assert.IsTrue(buf2.All(b => b == 0x22));
    }

    [TestCase(512)]
    [TestCase(4096)]
    public async Task UnalignedRead_RespectsDeviceSectorAlignmentFor512And4096(int sectorSize)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("VssDiskWrapper is Windows-only.");
            return;
        }

        var volumeData = new byte[sectorSize * 4];
        for (int i = 0; i < volumeData.Length; i++)
            volumeData[i] = (byte)(i % 251);

        var rawDisk = new FakeRawDisk(new byte[sectorSize * 8], sectorSize);
        var handle = new FakeSnapshotHandle(volumeData, sectorSize);
        using var wrapper = new VssDiskWrapper(rawDisk, [(sectorSize, sectorSize * 5, handle)]);

        // Unaligned offset crossing a sector boundary
        var unalignedVolumeOffset = sectorSize - 17;
        var length = 123;
        var dest = new byte[length];

        var bytesRead = await wrapper.ReadBytesAsync(sectorSize + unalignedVolumeOffset, dest, CancellationToken.None);

        Assert.AreEqual(length, bytesRead);
        Assert.AreEqual(volumeData.AsSpan(unalignedVolumeOffset, length).ToArray(), dest);
    }

    [Test]
    public async Task IoErrorAndCancellation_ReleaseVolumeLockForSubsequentReads()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("VssDiskWrapper is Windows-only.");
            return;
        }

        const int sectorSize = 512;
        var volumeData = Enumerable.Repeat((byte)0x77, sectorSize * 4).ToArray();
        var failRead = true;

        var rawDisk = new FakeRawDisk(new byte[sectorSize * 8], sectorSize);
        var handle = new FakeSnapshotHandle(volumeData, sectorSize, shouldFailRead: () => failRead);
        using var wrapper = new VssDiskWrapper(rawDisk, [(0, sectorSize * 4, handle)]);

        // First call throws IOException
        Assert.ThrowsAsync<IOException>(async () => await wrapper.ReadBytesAsync(0, new byte[sectorSize], CancellationToken.None));

        // Second call is cancelled
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAsync<TaskCanceledException>(async () => await wrapper.ReadBytesAsync(0, new byte[sectorSize], cts.Token));

        // Third call succeeds, proving the per-volume lock was properly released
        failRead = false;
        var buf = new byte[sectorSize];
        var read = await wrapper.ReadBytesAsync(0, buf, CancellationToken.None);
        Assert.AreEqual(sectorSize, read);
        Assert.IsTrue(buf.All(b => b == 0x77));
    }

    [Test]
    public async Task Dispose_WaitsBoundedTimeoutWhenReadHangsAndStillDisposesOtherVolumes()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("VssDiskWrapper is Windows-only.");
            return;
        }

        const int sectorSize = 512;
        var vol1Data = Enumerable.Repeat((byte)0x33, sectorSize * 4).ToArray();
        var vol2Data = Enumerable.Repeat((byte)0x44, sectorSize * 4).ToArray();

        using var readEnteredSeek = new ManualResetEventSlim(false);
        using var allowReadToContinue = new ManualResetEventSlim(false);

        var rawDisk = new FakeRawDisk(new byte[sectorSize * 16], sectorSize);
        var handle1 = new FakeSnapshotHandle(vol1Data, sectorSize, onAfterSeek: _ =>
        {
            readEnteredSeek.Set();
            allowReadToContinue.Wait(TimeSpan.FromSeconds(10));
        });
        var handle2 = new FakeSnapshotHandle(vol2Data, sectorSize);

        using var wrapper = new VssDiskWrapper(
            rawDisk,
            [(0, sectorSize * 4, handle1), (sectorSize * 4, sectorSize * 8, handle2)],
            TimeSpan.FromMilliseconds(150));

        var readTask = wrapper.ReadBytesAsync(0, new byte[sectorSize], CancellationToken.None);
        try
        {
            Assert.IsTrue(readEnteredSeek.Wait(TimeSpan.FromSeconds(5)));

            var sw = Stopwatch.StartNew();
            wrapper.Dispose();
            sw.Stop();

            Assert.Less(sw.Elapsed, TimeSpan.FromSeconds(3), "Dispose should not hang indefinitely on a stuck volume read.");
            Assert.IsTrue(handle1.Disposed);
            Assert.IsTrue(handle2.Disposed);
            Assert.IsTrue(rawDisk.Disposed);

            Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await wrapper.ReadBytesAsync(0, new byte[sectorSize], CancellationToken.None));
        }
        finally
        {
            allowReadToContinue.Set();
        }

        var read = await readTask;
        Assert.AreEqual(sectorSize, read);
    }

    [Test]
    public async Task Dispose_WaitsForInFlightReadWithinTimeoutBeforeDisposingHandle()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Ignore("VssDiskWrapper is Windows-only.");
            return;
        }

        const int sectorSize = 512;
        var volumeData = Enumerable.Repeat((byte)0x42, sectorSize * 4).ToArray();

        using var readEnteredSeek = new ManualResetEventSlim(false);
        using var allowReadToContinue = new ManualResetEventSlim(false);

        var rawDisk = new FakeRawDisk(new byte[sectorSize * 8], sectorSize);
        var handle = new FakeSnapshotHandle(volumeData, sectorSize, onAfterSeek: _ =>
        {
            readEnteredSeek.Set();
            allowReadToContinue.Wait(TimeSpan.FromSeconds(10));
        });

        using var wrapper = new VssDiskWrapper(
            rawDisk,
            [(0, sectorSize * 4, handle)],
            TimeSpan.FromSeconds(5));

        var buf = new byte[sectorSize];
        var readTask = wrapper.ReadBytesAsync(0, buf, CancellationToken.None);
        try
        {
            Assert.IsTrue(readEnteredSeek.Wait(TimeSpan.FromSeconds(5)));

            var disposeTask = Task.Run(() => wrapper.Dispose());
            await Task.Delay(50);

            Assert.IsFalse(disposeTask.IsCompleted, "Dispose should wait for the in-flight read while within timeout.");
            Assert.IsFalse(handle.Disposed, "Snapshot handle must not be disposed while in-flight read is still running within timeout.");

            allowReadToContinue.Set();
            await Task.WhenAll(readTask, disposeTask);

            Assert.AreEqual(sectorSize, await readTask);
            Assert.IsTrue(buf.All(b => b == 0x42));
            Assert.IsTrue(handle.Disposed);
            Assert.IsTrue(rawDisk.Disposed);

            Assert.ThrowsAsync<ObjectDisposedException>(async () =>
                await wrapper.ReadBytesAsync(0, new byte[sectorSize], CancellationToken.None));
        }
        finally
        {
            allowReadToContinue.Set();
        }
    }
}
