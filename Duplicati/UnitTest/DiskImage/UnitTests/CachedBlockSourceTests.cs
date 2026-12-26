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

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests that blocks are kept in memory after the fetched blocks are released.
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
public class CachedBlockSourceTests
{
    private const int BlockSize = 1024;

    /// <summary>
    /// Serves blocks that hold their own number. The block at the address <see cref="Missing"/> is not in the backup.
    /// </summary>
    private sealed class CountingBlockSource : IImageBlockSource
    {
        public const long Missing = 100 * BlockSize;

        private readonly HashSet<long> m_available = new();
        public readonly List<long[]> Fetches = new();
        public int Reads;
        public int Releases;

        public Task FetchAsync(IReadOnlyCollection<long> blockAddresses, CancellationToken cancellationToken)
        {
            Fetches.Add(blockAddresses.ToArray());
            m_available.UnionWith(blockAddresses);
            return Task.CompletedTask;
        }

        public Task<byte[]?> ReadBlockAsync(long blockAddress, CancellationToken cancellationToken)
        {
            Assert.That(m_available, Does.Contain(blockAddress), "A block was read before it was fetched");
            Reads++;
            return Task.FromResult(blockAddress == Missing ? null : Enumerable.Repeat((byte)(blockAddress / BlockSize), BlockSize).ToArray());
        }

        public void Release()
        {
            Releases++;
            m_available.Clear();
        }
    }

    private static async Task<byte[]?> ReadAsync(CachedBlockSource cache, long block)
    {
        await cache.FetchAsync([block * BlockSize], CancellationToken.None);
        return await cache.ReadBlockAsync(block * BlockSize, CancellationToken.None);
    }

    [Test]
    public async Task BlocksAreKeptAfterReleaseAsync()
    {
        var source = new CountingBlockSource();
        var cache = new CachedBlockSource(source, 8 * BlockSize);

        Assert.That((await ReadAsync(cache, 3))![0], Is.EqualTo(3));
        Assert.That(await ReadAsync(cache, 100), Is.Null);
        cache.Release();
        Assert.That(source.Releases, Is.EqualTo(1));

        Assert.That((await ReadAsync(cache, 3))![0], Is.EqualTo(3));
        Assert.That(await ReadAsync(cache, 100), Is.Null, "A block that is not in the backup is kept as well");
        Assert.That(source.Fetches, Has.Count.EqualTo(2));
        Assert.That(source.Reads, Is.EqualTo(2));
    }

    [Test]
    public async Task OnlyBlocksThatAreNotKeptAreFetchedAsync()
    {
        var source = new CountingBlockSource();
        var cache = new CachedBlockSource(source, 8 * BlockSize);
        await ReadAsync(cache, 1);
        cache.Release();

        await cache.FetchAsync([1 * BlockSize, 2 * BlockSize], CancellationToken.None);
        Assert.That(source.Fetches.Last(), Is.EqualTo(new long[] { 2 * BlockSize }));
    }

    [Test]
    public async Task BlocksAreNotKeptWhenTurnedOffAsync()
    {
        var source = new CountingBlockSource();
        var cache = new CachedBlockSource(source, 8 * BlockSize) { KeepBlocks = false };
        await ReadAsync(cache, 1);
        cache.Release();
        await ReadAsync(cache, 1);
        Assert.That(source.Reads, Is.EqualTo(2));
    }

    [Test]
    public async Task BlocksStayUntilReleaseAndOldBlocksAreRemovedAsync()
    {
        var source = new CountingBlockSource();
        var cache = new CachedBlockSource(source, 4 * BlockSize);

        // More blocks than there is room for, in one go
        await cache.FetchAsync(Enumerable.Range(0, 6).Select(x => (long)x * BlockSize).ToArray(), CancellationToken.None);
        for (var i = 0; i < 6; i++)
            Assert.That((await cache.ReadBlockAsync(i * BlockSize, CancellationToken.None))![0], Is.EqualTo(i));
        // The blocks that were kept are still there, and the others are read from the source
        for (var i = 0; i < 6; i++)
            Assert.That((await cache.ReadBlockAsync(i * BlockSize, CancellationToken.None))![0], Is.EqualTo(i));
        Assert.That(source.Reads, Is.EqualTo(6 + 2));

        // Half of the room is freed, starting with the blocks that were used first
        cache.Release();
        await cache.FetchAsync(Enumerable.Range(0, 4).Select(x => (long)x * BlockSize).ToArray(), CancellationToken.None);
        Assert.That(source.Fetches.Last(), Is.EqualTo(new long[] { 0, 1 * BlockSize }));
    }
}
