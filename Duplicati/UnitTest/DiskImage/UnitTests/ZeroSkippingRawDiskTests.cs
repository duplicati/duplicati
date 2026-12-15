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
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace Duplicati.UnitTest.DiskImage.UnitTests;

#nullable enable

[TestFixture]
[Category("DiskImageUnit")]
public class ZeroSkippingRawDiskTests
{
    private const int SectorSize = 512;
    private const int BlockSize = 64 * 1024;
    private const int DiskSize = 16 * BlockSize;

    [Test]
    public async Task Test_ZeroSkippingRawDisk_ZeroBlockOnZeroRegion_IsNotWritten_Async()
    {
        var inner = new MemoryRawDisk(DiskSize, SectorSize);
        using var disk = new ZeroSkippingRawDisk(inner);

        var written = await disk.WriteBytesAsync(BlockSize, new byte[BlockSize], CancellationToken.None);

        Assert.AreEqual(BlockSize, written, "The skipped write should report the full length");
        Assert.AreEqual(0, inner.WriteCount, "A zero block on a zero region should not be written");
        Assert.AreEqual(BlockSize, disk.SkippedBytes);
    }

    [Test]
    public async Task Test_ZeroSkippingRawDisk_ZeroBlockOnDataRegion_IsWritten_Async()
    {
        var inner = new MemoryRawDisk(DiskSize, SectorSize);
        // Old data in the last sector of the block must be cleared
        inner.Data[2 * BlockSize - 1] = 0xAA;
        using var disk = new ZeroSkippingRawDisk(inner);

        await disk.WriteBytesAsync(BlockSize, new byte[BlockSize], CancellationToken.None);

        Assert.AreEqual(1, inner.WriteCount, "A zero block on a region with data should be written");
        Assert.AreEqual(0, disk.SkippedBytes);
        Assert.IsFalse(inner.Data.AsSpan(BlockSize, BlockSize).ContainsAnyExcept((byte)0), "The region should read as zero after the write");
    }

    [Test]
    public async Task Test_ZeroSkippingRawDisk_DataBlock_IsWritten_Async()
    {
        var inner = new MemoryRawDisk(DiskSize, SectorSize);
        using var disk = new ZeroSkippingRawDisk(inner);
        var data = Enumerable.Range(0, BlockSize).Select(i => (byte)(i % 251)).ToArray();

        await disk.WriteBytesAsync(3 * BlockSize, data, CancellationToken.None);

        Assert.AreEqual(1, inner.WriteCount);
        Assert.AreEqual(0, disk.SkippedBytes);
        CollectionAssert.AreEqual(data, inner.Data.AsSpan(3 * BlockSize, BlockSize).ToArray());
    }

    [Test]
    public async Task Test_ZeroSkippingRawDisk_ZeroSectors_AreSkipped_Async()
    {
        var inner = new MemoryRawDisk(DiskSize, SectorSize);
        using var disk = new ZeroSkippingRawDisk(inner);

        await disk.WriteSectorsAsync(4, new byte[4 * SectorSize], CancellationToken.None);

        Assert.AreEqual(0, inner.WriteCount);
        Assert.AreEqual(4 * SectorSize, disk.SkippedBytes);
    }

    [Test]
    public void Test_ZeroSkippingRawDisk_WriteBeyondEnd_IsPassedOn()
    {
        var inner = new MemoryRawDisk(DiskSize, SectorSize);
        using var disk = new ZeroSkippingRawDisk(inner);

        Assert.ThrowsAsync<InvalidOperationException>(async () => await disk.WriteBytesAsync(DiskSize - SectorSize, new byte[2 * SectorSize], CancellationToken.None));
        Assert.AreEqual(0, disk.SkippedBytes);
    }

    [Test]
    public void Test_ZeroSkippingRawDisk_ReadOnlyDisk_IsPassedOn()
    {
        var inner = new MemoryRawDisk(DiskSize, SectorSize, writeable: false);
        using var disk = new ZeroSkippingRawDisk(inner);

        Assert.ThrowsAsync<InvalidOperationException>(async () => await disk.WriteBytesAsync(0, new byte[SectorSize], CancellationToken.None));
        Assert.AreEqual(0, disk.SkippedBytes);
    }

    [Test]
    public void Test_ZeroSkippingRawDisk_DisposesWrappedDisk()
    {
        var inner = new MemoryRawDisk(DiskSize, SectorSize);
        var disk = new ZeroSkippingRawDisk(inner);

        disk.Dispose();

        Assert.IsTrue(inner.Disposed);
    }

    [TestCase(null, false)]
    [TestCase("false", false)]
    [TestCase("true", true)]
    public void Test_RestoreProvider_WrapsTargetDisk_OnlyWithSkipZeroBlocksOption(string? value, bool wrapped)
    {
        var options = new Dictionary<string, string?>();
        if (value != null)
            options[OptionsHelper.DISK_RESTORE_SKIP_ZERO_BLOCKS_OPTION] = value;

        // The device is only opened in Initialize, so any device path will do
        var device = OperatingSystem.IsWindows() ? @"\\.\PhysicalDrive99" : "/dev/duplicati-test";
        using var provider = new Duplicati.Library.SourceProvider.DiskImage.RestoreProvider($"diskimage://{device}", options);
        var disk = new MemoryRawDisk(DiskSize, SectorSize);

        var target = provider.WrapTargetDisk(disk);

        if (wrapped)
            Assert.IsInstanceOf<ZeroSkippingRawDisk>(target);
        else
            Assert.AreSame(disk, target);
    }

    [Test]
    public void Test_SkipZeroBlocksOption_IsListed()
    {
        Assert.IsTrue(OptionsHelper.SupportedCommands.Any(c => c.Name == OptionsHelper.DISK_RESTORE_SKIP_ZERO_BLOCKS_OPTION));
    }

    /// <summary>
    /// An in-memory disk that counts writes.
    /// </summary>
    private sealed class MemoryRawDisk(int size, int sectorSize, bool writeable = true) : IRawDisk
    {
        public byte[] Data { get; } = new byte[size];
        public int WriteCount { get; private set; }
        public bool Disposed { get; private set; }

        public static string Prefix => string.Empty;
        public string DevicePath => "memory";
        public long Size => Data.Length;
        public int SectorSize => sectorSize;
        public long Sectors => Data.Length / sectorSize;
        public bool IsWriteable => writeable;

        public Task<bool> AutoUnmountAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<string?> InitializeAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<string?> InitializeAsync(bool enableWrite, CancellationToken cancellationToken) => Task.FromResult<string?>(null);
        public Task<bool> FinalizeAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<Stream> ReadSectorsAsync(long startSector, int sectorCount, CancellationToken cancellationToken)
            => ReadBytesAsync(startSector * sectorSize, sectorCount * sectorSize, cancellationToken);

        public Task<Stream> ReadBytesAsync(long offset, int length, CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new MemoryStream(Data, (int)offset, length, false));

        public Task<int> ReadBytesAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            Data.AsMemory((int)offset, destination.Length).CopyTo(destination);
            return Task.FromResult(destination.Length);
        }

        public Task<int> WriteSectorsAsync(long startSector, byte[] data, CancellationToken cancellationToken)
            => WriteBytesAsync(startSector * sectorSize, data, cancellationToken);

        public Task<int> WriteBytesAsync(long offset, byte[] data, CancellationToken cancellationToken)
            => WriteBytesAsync(offset, data.AsMemory(), cancellationToken);

        public Task<int> WriteBytesAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            if (!writeable)
                throw new InvalidOperationException("Disk not opened for write access.");
            if (offset + data.Length > Size)
                throw new InvalidOperationException("The requested write would write beyond disk size.");

            WriteCount++;
            data.CopyTo(Data.AsMemory((int)offset));
            return Task.FromResult(data.Length);
        }

        public static async IAsyncEnumerable<PhysicalDriveInfo> ListPhysicalDrivesAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public void Dispose() => Disposed = true;
    }
}
