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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.Export;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace Duplicati.UnitTest.DiskImage.UnitTests;

#nullable enable

[TestFixture]
[Category("DiskImageUnit")]
public class NbdExportTests
{
    private const long MiB = 1024 * 1024;
    private const string DiskRoot = "/backup/dev/sdb/";

    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"duplicati-nbd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, true);
    }

    #region NBD server

    /// <summary>
    /// A disk held in memory.
    /// </summary>
    private sealed class MemoryDevice(int size, bool readOnly = false) : IExportDevice
    {
        public readonly byte[] Data = new byte[size];
        public int Flushes;

        public long Size => Data.Length;
        public bool ReadOnly => readOnly;

        public Task ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            Data.AsMemory((int)offset, destination.Length).CopyTo(destination);
            return Task.CompletedTask;
        }

        public Task WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            data.CopyTo(Data.AsMemory((int)offset));
            return Task.CompletedTask;
        }

        public Task FlushAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Flushes);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// A minimal NBD client, written from the protocol description so the
    /// server is not tested against its own understanding of the protocol.
    /// </summary>
    private sealed class NbdClient : IAsyncDisposable
    {
        private readonly TcpClient m_client = new();
        private NetworkStream m_stream = null!;
        private ulong m_cookie;

        public ushort HandshakeFlags { get; private set; }

        public static async Task<NbdClient> ConnectAsync(IPEndPoint endpoint)
        {
            var client = new NbdClient();
            await client.m_client.ConnectAsync(endpoint);
            client.m_stream = client.m_client.GetStream();

            var greeting = await client.ReadAsync(18);
            Assert.AreEqual(0x4e42444d41474943UL, BinaryPrimitives.ReadUInt64BigEndian(greeting), "NBDMAGIC");
            Assert.AreEqual(0x49484156454F5054UL, BinaryPrimitives.ReadUInt64BigEndian(greeting.AsSpan(8)), "IHAVEOPT");
            client.HandshakeFlags = BinaryPrimitives.ReadUInt16BigEndian(greeting.AsSpan(16));

            // Fixed newstyle, no zeroes
            await client.WriteAsync(new byte[] { 0, 0, 0, 3 });
            return client;
        }

        public async Task SendOptionAsync(uint option, byte[] data)
        {
            var header = new byte[16];
            BinaryPrimitives.WriteUInt64BigEndian(header, 0x49484156454F5054);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), option);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12), (uint)data.Length);
            await WriteAsync(header);
            await WriteAsync(data);
        }

        public async Task<(uint Option, uint Type, byte[] Data)> ReadOptionReplyAsync()
        {
            var header = await ReadAsync(20);
            Assert.AreEqual(0x3e889045565a9UL, BinaryPrimitives.ReadUInt64BigEndian(header), "Option reply magic");
            var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(16));
            return (BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8)), BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(12)), await ReadAsync((int)length));
        }

        public static byte[] GoData(string name)
        {
            var bytes = Encoding.UTF8.GetBytes(name);
            var data = new byte[4 + bytes.Length + 2];
            BinaryPrimitives.WriteUInt32BigEndian(data, (uint)bytes.Length);
            bytes.CopyTo(data, 4);
            return data;
        }

        /// <summary>
        /// Sends NBD_OPT_GO and reads the replies up to the acknowledgement.
        /// </summary>
        /// <returns>The size and transmission flags of the export.</returns>
        public async Task<(long Size, ushort Flags)> GoAsync(string name)
        {
            await SendOptionAsync(7, GoData(name));
            long size = -1;
            ushort flags = 0;
            while (true)
            {
                var (option, type, data) = await ReadOptionReplyAsync();
                Assert.AreEqual(7u, option);
                if (type == 1)
                    return (size, flags);
                Assert.AreEqual(3u, type, "Only information replies come before the acknowledgement.");
                if (BinaryPrimitives.ReadUInt16BigEndian(data) == 0)
                {
                    size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(2));
                    flags = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(10));
                }
            }
        }

        public async Task<(uint Error, byte[] Data)> RequestAsync(ushort type, long offset, int length, byte[]? data = null, ushort flags = 0)
        {
            var cookie = ++m_cookie;
            var request = new byte[28];
            BinaryPrimitives.WriteUInt32BigEndian(request, 0x25609513);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(4), flags);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(6), type);
            BinaryPrimitives.WriteUInt64BigEndian(request.AsSpan(8), cookie);
            BinaryPrimitives.WriteUInt64BigEndian(request.AsSpan(16), (ulong)offset);
            BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(24), (uint)length);
            await WriteAsync(request);
            if (data != null)
                await WriteAsync(data);

            var reply = await ReadAsync(16);
            Assert.AreEqual(0x67446698u, BinaryPrimitives.ReadUInt32BigEndian(reply), "Simple reply magic");
            Assert.AreEqual(cookie, BinaryPrimitives.ReadUInt64BigEndian(reply.AsSpan(8)), "The reply carries the request cookie.");
            var error = BinaryPrimitives.ReadUInt32BigEndian(reply.AsSpan(4));
            return (error, type == 0 && error == 0 ? await ReadAsync(length) : []);
        }

        public async Task DisconnectAsync()
        {
            // NBD_CMD_DISC has no reply
            var request = new byte[28];
            BinaryPrimitives.WriteUInt32BigEndian(request, 0x25609513);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(6), 2);
            await WriteAsync(request);
        }

        public async Task<byte[]> ReadAsync(int length)
        {
            var buffer = new byte[length];
            await m_stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            return buffer;
        }

        private Task WriteAsync(byte[] data) => m_stream.WriteAsync(data).AsTask();

        public ValueTask DisposeAsync()
        {
            m_client.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static NbdServer StartServer(IExportDevice device, string name = "disk", int maximumConnections = 8, TimeSpan? handshakeTimeout = null)
    {
        var server = new NbdServer(device, new IPEndPoint(IPAddress.Loopback, 0), name, maximumConnections, handshakeTimeout ?? TimeSpan.FromSeconds(30));
        server.Start();
        return server;
    }

    [Test]
    public async Task Test_Nbd_GoReadWriteFlush()
    {
        var device = new MemoryDevice(8 * (int)MiB);
        await using var server = StartServer(device);
        await using var client = await NbdClient.ConnectAsync(server.LocalEndpoint);
        Assert.AreEqual(3, client.HandshakeFlags, "Fixed newstyle and no zeroes are offered.");

        // Structured replies are not offered, so the client uses simple replies
        await client.SendOptionAsync(8, []);
        var unsupported = await client.ReadOptionReplyAsync();
        Assert.AreEqual(0x80000001u, unsupported.Type);

        var (size, flags) = await client.GoAsync("disk");
        Assert.AreEqual(8 * MiB, size);
        Assert.AreEqual(1, flags & 1, "The flags field is used.");
        Assert.AreEqual(0, flags & 2, "The disk is writable.");
        Assert.AreEqual(4, flags & 4, "Flush is supported.");

        var data = Enumerable.Range(0, 8192).Select(i => (byte)(i % 253)).ToArray();
        var write = await client.RequestAsync(1, MiB - 4096, data.Length, data);
        Assert.AreEqual(0u, write.Error);
        CollectionAssert.AreEqual(data, device.Data.AsSpan((int)MiB - 4096, data.Length).ToArray());

        var read = await client.RequestAsync(0, MiB - 4096, data.Length);
        Assert.AreEqual(0u, read.Error);
        CollectionAssert.AreEqual(data, read.Data);

        Assert.AreEqual(0u, (await client.RequestAsync(3, 0, 0)).Error);
        Assert.AreEqual(1, device.Flushes);

        // A write with FUA is flushed as well
        Assert.AreEqual(0u, (await client.RequestAsync(1, 0, 512, new byte[512], flags: 1)).Error);
        Assert.AreEqual(2, device.Flushes);

        await client.DisconnectAsync();
    }

    [Test]
    public async Task Test_Nbd_ExportNameListAndUnknownExport()
    {
        var device = new MemoryDevice((int)MiB);
        await using var server = StartServer(device, "server01");

        await using (var client = await NbdClient.ConnectAsync(server.LocalEndpoint))
        {
            await client.SendOptionAsync(3, []);
            var entry = await client.ReadOptionReplyAsync();
            Assert.AreEqual(2u, entry.Type, "NBD_REP_SERVER");
            Assert.AreEqual("server01", Encoding.UTF8.GetString(entry.Data, 4, entry.Data.Length - 4));
            Assert.AreEqual(1u, (await client.ReadOptionReplyAsync()).Type, "NBD_REP_ACK");

            await client.SendOptionAsync(7, NbdClient.GoData("other"));
            Assert.AreEqual(0x80000006u, (await client.ReadOptionReplyAsync()).Type, "NBD_REP_ERR_UNKNOWN");

            // The default (empty) export name selects the export as well
            var (size, _) = await client.GoAsync("");
            Assert.AreEqual(MiB, size);
        }

        // The old NBD_OPT_EXPORT_NAME option, which older clients use
        device.Data[700] = 0x42;
        await using (var client = await NbdClient.ConnectAsync(server.LocalEndpoint))
        {
            await client.SendOptionAsync(1, Encoding.UTF8.GetBytes("server01"));
            // The export size and flags, without the 124 zero bytes as NBD_FLAG_C_NO_ZEROES was sent
            var reply = await client.ReadAsync(10);
            Assert.AreEqual((ulong)MiB, BinaryPrimitives.ReadUInt64BigEndian(reply));

            var read = await client.RequestAsync(0, 512, 512);
            Assert.AreEqual(0x42, read.Data[188]);
        }
    }

    [Test]
    public async Task Test_Nbd_ReadOnlyAndOutOfRange()
    {
        var device = new MemoryDevice((int)MiB, readOnly: true);
        await using var server = StartServer(device);
        await using var client = await NbdClient.ConnectAsync(server.LocalEndpoint);
        var (_, flags) = await client.GoAsync("disk");
        Assert.AreEqual(2, flags & 2, "The disk is read-only.");

        Assert.AreEqual(1u, (await client.RequestAsync(1, 0, 512, new byte[512])).Error, "EPERM");
        Assert.AreEqual(22u, (await client.RequestAsync(0, MiB - 512, 1024)).Error, "EINVAL");
        Assert.AreEqual(0u, (await client.RequestAsync(0, MiB - 512, 512)).Error, "The connection stays usable.");
    }

    /// <summary>
    /// Reads from a connection until the server closes it.
    /// </summary>
    /// <returns><c>true</c> if the server closed the connection within the time.</returns>
    private static async Task<bool> IsClosedByServerAsync(NetworkStream stream, TimeSpan within)
    {
        var buffer = new byte[64];
        using var timeout = new CancellationTokenSource(within);
        try
        {
            while (await stream.ReadAsync(buffer, timeout.Token) > 0)
            {
            }
            return true;
        }
        catch (IOException)
        {
            return !timeout.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    [Test]
    public async Task Test_Nbd_RefusesConnectionsOverTheLimit()
    {
        var device = new MemoryDevice((int)MiB);
        await using var server = StartServer(device, maximumConnections: 2);
        var first = await NbdClient.ConnectAsync(server.LocalEndpoint);
        await using var second = await NbdClient.ConnectAsync(server.LocalEndpoint);
        await second.GoAsync("disk");

        using (var third = new TcpClient())
        {
            await third.ConnectAsync(server.LocalEndpoint);
            Assert.IsTrue(await IsClosedByServerAsync(third.GetStream(), TimeSpan.FromSeconds(10)), "A connection over the limit is closed without a greeting.");
        }

        Assert.AreEqual(0u, (await second.RequestAsync(0, 0, 512)).Error, "The open connections are still served.");

        // Once a connection closes, a new one is served again
        await first.DisposeAsync();
        NbdClient? again = null;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (again == null)
        {
            try
            {
                again = await NbdClient.ConnectAsync(server.LocalEndpoint);
            }
            catch (Exception ex) when (ex is EndOfStreamException or IOException && DateTime.UtcNow < deadline)
            {
                // The server has not noticed the closed connection yet
                await Task.Delay(50);
            }
        }
        await using (again)
        {
            await again.GoAsync("disk");
            Assert.AreEqual(0u, (await again.RequestAsync(0, 0, 512)).Error);
        }
    }

    [Test]
    public async Task Test_Nbd_SilentClientIsDisconnectedAfterTheHandshakeTimeout()
    {
        var device = new MemoryDevice((int)MiB);
        await using var server = StartServer(device, handshakeTimeout: TimeSpan.FromMilliseconds(500));

        // A client that connects and never answers the greeting
        using (var silent = new TcpClient())
        {
            await silent.ConnectAsync(server.LocalEndpoint);
            var stream = silent.GetStream();
            await stream.ReadExactlyAsync(new byte[18]);
            Assert.IsTrue(await IsClosedByServerAsync(stream, TimeSpan.FromSeconds(10)), "The silent client is disconnected.");
        }

        // The timeout covers only the handshake: an idle client that chose the export stays connected
        await using var client = await NbdClient.ConnectAsync(server.LocalEndpoint);
        await client.GoAsync("disk");
        await Task.Delay(1500);
        Assert.AreEqual(0u, (await client.RequestAsync(0, 0, 512)).Error, "The idle client is still served.");
    }

    [Test]
    public async Task Test_Nbd_IdleConnectionIsCheckedWithKeepAlive()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("The timers of a connection are read from /proc/net/tcp");

        var device = new MemoryDevice((int)MiB);
        await using var server = StartServer(device);
        await using var client = await NbdClient.ConnectAsync(server.LocalEndpoint);
        await client.GoAsync("disk");

        // The columns are: number, local address, remote address, state, queues, timer:expiry, ...
        // State 01 is an established connection. Timer 02 is the keepalive timer, and its expiry is in 1/100 s
        var localPort = $":{server.LocalEndpoint.Port:X4}";
        var deadline = DateTime.UtcNow.AddSeconds(10);
        string[] timer;
        do
        {
            await Task.Delay(50);
            timer = File.ReadLines("/proc/net/tcp")
                .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Single(columns => columns[1].EndsWith(localPort, StringComparison.Ordinal) && columns[3] == "01")[5]
                .Split(':');
        } while (timer[0] != "02" && DateTime.UtcNow < deadline);

        Assert.AreEqual("02", timer[0], "The keepalive timer runs on the idle connection.");
        var expiry = Convert.ToInt64(timer[1], 16);
        Assert.That(expiry, Is.GreaterThan(0).And.LessThanOrEqualTo(NbdServer.KeepAliveIdleSeconds * 100), "The first check does not wait for the system default of two hours.");
    }

    #endregion

    #region Disk from a backup

    /// <summary>
    /// A backup of a disk with two partitions, held in memory.
    /// </summary>
    private sealed class FakeBackup
    {
        public readonly GeometryMetadata Geometry;
        public readonly Dictionary<string, byte[]> Items = new(StringComparer.Ordinal);
        public readonly byte[] Expected;
        public readonly ConcurrentQueue<string[]> Calls = new();
        public int FailNext;
        public int DelayMs;
        /// <summary>
        /// Holds the next restore until it is completed.
        /// </summary>
        public TaskCompletionSource? Hold;
        /// <summary>
        /// Set when a held restore was cancelled.
        /// </summary>
        public volatile bool Cancelled;
        /// <summary>
        /// Items whose restore fails the given number of times, like a damaged volume.
        /// </summary>
        public readonly ConcurrentDictionary<string, int> FailingItems = new(StringComparer.Ordinal);

        public FakeBackup()
        {
            Geometry = new GeometryMetadata
            {
                Disk = new DiskGeometry { DevicePath = "/dev/sdb", SectorSize = 512, Size = 32 * MiB, Sectors = 32 * MiB / 512, TableType = PartitionTableType.GPT },
                PartitionTable = new PartitionTableGeometry { Type = PartitionTableType.GPT, SectorSize = 512, HasProtectiveMbr = true, HeaderSize = 92, DiskGuid = Guid.NewGuid() },
                Partitions =
                [
                    new PartitionGeometry { Number = 1, Type = PartitionType.Primary, FilesystemType = FileSystemType.Unknown, StartOffset = 1 * MiB, Size = 8 * MiB, Name = "first", VolumeGuid = Guid.NewGuid(), TableType = PartitionTableType.GPT },
                    new PartitionGeometry { Number = 2, Type = PartitionType.Primary, FilesystemType = FileSystemType.NTFS, StartOffset = 9 * MiB, Size = 20 * MiB, Name = "second", VolumeGuid = Guid.NewGuid(), TableType = PartitionTableType.GPT }
                ]
            };

            Expected = new byte[32 * MiB];
            // Partition 1 is stored in full, partition 2 like a parsed file system: only some blocks
            for (var block = 0; block < 8; block++)
                AddBlock("part_GPT_1/fs_Unknown/", 1, 1 * MiB, block);
            foreach (var block in new[] { 0, 1, 4, 5, 6, 12, 19 })
                AddBlock("part_GPT_2/fs_NTFS/", 2, 9 * MiB, block);

            Items[DiskRoot + "geometry.json"] = Encoding.UTF8.GetBytes(Geometry.ToJson());
            Items[DiskRoot + "part_GPT_2/partitioninfo.json"] = "{}"u8.ToArray();

            var table = PartitionTableSynthesizer.SynthesizePartitionTable(Geometry)!;
            table.CopyTo(Expected, 0);
        }

        private void AddBlock(string folder, int partition, long start, int block)
        {
            var data = new byte[MiB];
            for (var i = 0; i < data.Length; i++)
                data[i] = (byte)(partition * 31 + block * 7 + i / 512);
            Items[DiskRoot + folder + (block * MiB).ToString("X016")] = data;
            data.CopyTo(Expected, start + block * MiB);
        }

        public IEnumerable<(string Path, long Size)> List() => Items.Select(kv => (kv.Key, (long)kv.Value.Length));

        /// <summary>
        /// Restores items like a Duplicati restore to another folder: the items
        /// keep their paths below the folder.
        /// </summary>
        public async Task RestoreAsync(IReadOnlyList<string> paths, string folder, CancellationToken cancellationToken)
        {
            Calls.Enqueue([.. paths]);
            if (Interlocked.Exchange(ref Hold, null) is { } hold)
            {
                try
                {
                    await hold.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    Cancelled = true;
                    throw;
                }
            }
            if (DelayMs > 0)
                await Task.Delay(DelayMs, cancellationToken);
            if (Interlocked.Exchange(ref FailNext, 0) == 1)
                throw new IOException("The remote volume could not be downloaded.");
            foreach (var path in paths)
                if (FailingItems.TryGetValue(path, out var left) && left > 0 && FailingItems.TryUpdate(path, left - 1, left))
                    throw new IOException($"The volume with {path} is damaged.");

            foreach (var path in paths)
            {
                var target = Path.Combine(folder, path.TrimStart('/'));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllBytesAsync(target, Items[path], cancellationToken);
            }
        }
    }

    private async Task<(FakeBackup Backup, BackupDiskDevice Device)> CreateDeviceAsync(string fileName = "disk.img", bool readOnly = false)
    {
        var backup = new FakeBackup();
        var chunks = BackupDiskDevice.MapChunks(DiskRoot, backup.List(), backup.Geometry);
        var device = await BackupDiskDevice.CreateAsync(Path.Combine(_folder, fileName), backup.Geometry, chunks, backup.RestoreAsync,
            Path.Combine(_folder, "blocks"), readOnly, CancellationToken.None);
        return (backup, device);
    }

    /// <summary>
    /// The size of the secondary GPT (entries and header) at the end of the disk.
    /// </summary>
    private const int SecondaryGptSize = 33 * 512;

    /// <summary>
    /// Checks a disk against the expected content. The expected content has no
    /// secondary GPT, so the end of the disk is only checked for its header.
    /// </summary>
    private static void AssertDiskEquals(byte[] expected, byte[] actual)
    {
        Assert.AreEqual(expected.Length, actual.Length, "The disk size.");
        var length = expected.Length - SecondaryGptSize;
        for (var i = 0; i < length; i += (int)MiB)
        {
            var count = Math.Min((int)MiB, length - i);
            if (!expected.AsSpan(i, count).SequenceEqual(actual.AsSpan(i, count)))
                Assert.Fail($"The disk differs in the MiB at offset {i}.");
        }
        CollectionAssert.AreEqual("EFI PART"u8.ToArray(), actual.AsSpan(actual.Length - 512, 8).ToArray(), "The secondary GPT header.");
    }

    /// <summary>
    /// Reports progress on the calling thread, unlike <see cref="Progress{T}"/>.
    /// </summary>
    private sealed class SynchronousProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    private static async Task<byte[]> ReadAsync(IExportDevice device, long offset, int length)
    {
        var buffer = new byte[length];
        await device.ReadAsync(offset, buffer, CancellationToken.None);
        return buffer;
    }

    [Test]
    public void Test_MapChunks()
    {
        var backup = new FakeBackup();
        var chunks = BackupDiskDevice.MapChunks(DiskRoot, backup.List(), backup.Geometry);

        Assert.AreEqual(15, chunks.Count, "geometry.json and partitioninfo.json are not blocks.");
        Assert.AreEqual(1 * MiB, chunks[0].DiskOffset);
        Assert.AreEqual(DiskRoot + "part_GPT_1/fs_Unknown/", chunks[0].Group);
        Assert.AreEqual(9 * MiB + 19 * MiB, chunks[^1].DiskOffset);
        CollectionAssert.AreEqual(chunks.Select(c => c.DiskOffset).OrderBy(x => x), chunks.Select(c => c.DiskOffset), "The blocks are ordered by their offset.");

        // A Windows path
        var windows = BackupDiskDevice.MapChunks(@"C:\backup\disk\", [(@"C:\backup\disk\part_GPT_2\fs_NTFS\0000000000200000", MiB)], backup.Geometry);
        Assert.AreEqual(11 * MiB, windows.Single().DiskOffset);

        var ex = Assert.Throws<UserInformationException>(() => BackupDiskDevice.MapChunks(DiskRoot, [(DiskRoot + "part_GPT_1/fs_Unknown/0000000000800000", MiB)], backup.Geometry));
        Assert.AreEqual("DiskImageExportBlockOutsideDisk", ex!.HelpID);
    }

    [Test]
    public async Task Test_Device_RestoresOnlyWhatIsRead()
    {
        var (backup, device) = await CreateDeviceAsync();
        await using (device)
        {
            Assert.AreEqual(32 * MiB, device.Size);

            // The partition tables are there before anything is restored
            CollectionAssert.AreEqual("EFI PART"u8.ToArray(), await ReadAsync(device, 512, 8));
            CollectionAssert.AreEqual("EFI PART"u8.ToArray(), await ReadAsync(device, 32 * MiB - 512, 8), "The secondary GPT header is at the end of the disk.");
            Assert.AreEqual(0, backup.Calls.Count);

            // A block that is not in the backup reads as zeros without a restore
            CollectionAssert.AreEqual(new byte[4096], await ReadAsync(device, 9 * MiB + 2 * MiB, 4096));
            Assert.AreEqual(0, backup.Calls.Count);

            var read = await ReadAsync(device, 9 * MiB + 5 * MiB + 1000 * 512, 4096);
            CollectionAssert.AreEqual(backup.Expected.AsSpan((int)(9 * MiB + 5 * MiB + 1000 * 512), 4096).ToArray(), read);
            Assert.AreEqual(1, backup.Calls.Count);
            CollectionAssert.AreEqual(new[] { DiskRoot + "part_GPT_2/fs_NTFS/0000000000500000" }, backup.Calls.Single());

            // Read again: no restore
            await ReadAsync(device, 9 * MiB + 5 * MiB, 512);
            Assert.AreEqual(1, backup.Calls.Count);

            // A read across two partitions restores the blocks of each with one restore per folder
            await ReadAsync(device, 9 * MiB - 4096, 8192);
            Assert.AreEqual(3, backup.Calls.Count);
            Assert.AreEqual(3, device.RestoredChunks);
        }
    }

    [Test]
    public async Task Test_Device_ConcurrentReadsShareOneRestore()
    {
        var (backup, device) = await CreateDeviceAsync();
        await using (device)
        {
            backup.DelayMs = 300;
            var reads = Enumerable.Range(0, 8).Select(i => ReadAsync(device, 1 * MiB + 3 * MiB + i * 4096, 4096)).ToArray();
            await Task.WhenAll(reads);
            Assert.AreEqual(1, backup.Calls.Count, "The block is restored once.");
            for (var i = 0; i < reads.Length; i++)
                CollectionAssert.AreEqual(backup.Expected.AsSpan((int)(4 * MiB + i * 4096), 4096).ToArray(), reads[i].Result);
        }
    }

    [Test]
    public async Task Test_Device_ReadGoesBeforeQueuedBackgroundRestore()
    {
        var (backup, device) = await CreateDeviceAsync();
        await using (device)
        {
            // A read is being restored, and the background pass queues its first batch behind it
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            backup.Hold = hold;
            var first = ReadAsync(device, 9 * MiB + 5 * MiB, 512);
            await WaitUntilAsync(() => backup.Calls.Count == 1);
            var background = device.RestoreRemainingAsync(1, null, CancellationToken.None, attempts: 1, retryDelay: TimeSpan.Zero);
            await WaitUntilAsync(() => device.WaitingRestores == 1);

            // A read that comes later is restored before the background batch
            var second = ReadAsync(device, 9 * MiB + 12 * MiB, 512);
            await WaitUntilAsync(() => device.WaitingRestores == 2);
            hold.SetResult();
            await Task.WhenAll(first, second);
            Assert.AreEqual(0, await background);

            var calls = backup.Calls.ToArray();
            CollectionAssert.AreEqual(new[] { DiskRoot + "part_GPT_2/fs_NTFS/0000000000500000" }, calls[0]);
            CollectionAssert.AreEqual(new[] { DiskRoot + "part_GPT_2/fs_NTFS/0000000000C00000" }, calls[1], "The read the client waits for goes first.");
            CollectionAssert.AreEqual(new[] { DiskRoot + "part_GPT_1/fs_Unknown/0000000000000000" }, calls[2]);
        }
    }

    [Test]
    public async Task Test_Device_ReadOfQueuedBackgroundBlockMovesItForward()
    {
        var (backup, device) = await CreateDeviceAsync();
        await using (device)
        {
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            backup.Hold = hold;
            var first = ReadAsync(device, 9 * MiB + 5 * MiB, 512);
            await WaitUntilAsync(() => backup.Calls.Count == 1);

            // The background batch is queued, and a read is queued after it. A read
            // of the background block moves the batch forward, ahead of a read that
            // comes after it
            var background = device.RestoreRemainingAsync(1, null, CancellationToken.None, attempts: 1, retryDelay: TimeSpan.Zero);
            await WaitUntilAsync(() => device.WaitingRestores == 1);
            var other = ReadAsync(device, 9 * MiB + 19 * MiB, 512);
            await WaitUntilAsync(() => device.WaitingRestores == 2);
            var promoted = ReadAsync(device, 1 * MiB, 512);
            var later = ReadAsync(device, 9 * MiB + 12 * MiB, 512);
            await WaitUntilAsync(() => device.WaitingRestores == 3);
            hold.SetResult();
            await Task.WhenAll(first, other, promoted, later);
            Assert.AreEqual(0, await background);

            var calls = backup.Calls.ToArray();
            CollectionAssert.AreEqual(new[] { DiskRoot + "part_GPT_2/fs_NTFS/0000000001300000" }, calls[1]);
            CollectionAssert.AreEqual(new[] { DiskRoot + "part_GPT_1/fs_Unknown/0000000000000000" }, calls[2], "The background block a client waits for goes before the later read.");
            CollectionAssert.AreEqual(new[] { DiskRoot + "part_GPT_2/fs_NTFS/0000000000C00000" }, calls[3]);
            Assert.AreEqual(1, calls.Count(c => c.Contains(DiskRoot + "part_GPT_1/fs_Unknown/0000000000000000")), "The block is restored once.");
        }
    }

    [Test]
    public async Task Test_Device_DisposeStopsTheRunningRestore()
    {
        var (backup, device) = await CreateDeviceAsync();
        using var stop = new CancellationTokenSource();

        // A restore that only ends when it is cancelled, and a background batch queued behind it
        backup.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = ReadAsync(device, 9 * MiB + 5 * MiB, 512);
        await WaitUntilAsync(() => backup.Calls.Count == 1);
        var background = device.RestoreRemainingAsync(1, null, stop.Token, attempts: 1, retryDelay: TimeSpan.Zero);
        await WaitUntilAsync(() => device.WaitingRestores == 1);

        // Stopping as the command does: the background pass first, then the device
        stop.Cancel();
        var dispose = device.DisposeAsync().AsTask();
        Assert.AreSame(dispose, await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(10))), "Disposing does not wait for the running restore to finish.");
        await dispose;

        Assert.IsTrue(backup.Cancelled, "The running restore is cancelled.");
        Assert.AreEqual(1, backup.Calls.Count, "The queued restore does not start.");
        Assert.AreEqual(0, device.RestoredChunks);
        Assert.CatchAsync(async () => await read, "The read of the stopped restore fails.");
        Assert.CatchAsync<OperationCanceledException>(async () => await background);
        Assert.IsTrue(File.Exists(Path.Combine(_folder, "disk.img")), "The image file stays.");
    }

    [Test]
    public void Test_RestoreGate_OrdersUrgentFirst()
    {
        var gate = new RestoreGate();
        var running = gate.Enter(urgent: false);
        Assert.IsTrue(running.WaitAsync().IsCompleted, "The first restore runs at once.");

        var background = gate.Enter(urgent: false);
        var urgent = gate.Enter(urgent: true);
        var promoted = gate.Enter(urgent: false);
        var urgent2 = gate.Enter(urgent: true);
        promoted.Promote();
        Assert.AreEqual(4, gate.Waiting);

        var order = new List<RestoreGate.Ticket>();
        foreach (var _ in Enumerable.Range(0, 4))
        {
            (order.Count == 0 ? running : order[^1]).Release();
            order.Add(new[] { background, urgent, promoted, urgent2 }.Single(t => t.WaitAsync().IsCompleted && !order.Contains(t)));
        }
        CollectionAssert.AreEqual(new[] { urgent, urgent2, promoted, background }, order);

        order[^1].Release();
        Assert.IsTrue(gate.Enter(urgent: false).WaitAsync().IsCompleted, "The gate is free once every restore is released.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var timeout = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > timeout)
                Assert.Fail("The condition was not met in time.");
            await Task.Delay(10);
        }
    }

    [Test]
    public async Task Test_Device_FailedRestoreCanBeRetried()
    {
        var (backup, device) = await CreateDeviceAsync();
        await using (device)
        {
            backup.FailNext = 1;
            Assert.ThrowsAsync<IOException>(() => ReadAsync(device, 2 * MiB, 512));
            CollectionAssert.AreEqual(backup.Expected.AsSpan((int)(2 * MiB), 512).ToArray(), await ReadAsync(device, 2 * MiB, 512));
            Assert.AreEqual(2, backup.Calls.Count);
        }
    }

    [Test]
    public async Task Test_Device_BackgroundRestore_RetriesAFailedBatch()
    {
        var (backup, device) = await CreateDeviceAsync();
        await using (device)
        {
            backup.FailingItems[DiskRoot + "part_GPT_1/fs_Unknown/0000000000200000"] = 1;
            var missing = await device.RestoreRemainingAsync(4, null, CancellationToken.None, attempts: 3, retryDelay: TimeSpan.Zero);

            Assert.AreEqual(0, missing);
            Assert.AreEqual(device.ChunkCount, device.RestoredChunks);
            AssertDiskEquals(backup.Expected, await ReadAsync(device, 0, (int)device.Size));
        }
    }

    [Test]
    public async Task Test_Device_BackgroundRestore_SkipsABlockThatKeepsFailing()
    {
        var (backup, device) = await CreateDeviceAsync();
        await using (device)
        {
            var bad = DiskRoot + "part_GPT_2/fs_NTFS/0000000000500000";
            backup.FailingItems[bad] = int.MaxValue;

            // The export goes on: the restore does not throw, and restores everything else
            var missing = await device.RestoreRemainingAsync(1, null, CancellationToken.None, attempts: 2, retryDelay: TimeSpan.Zero);
            Assert.AreEqual(1, missing);
            Assert.AreEqual(device.ChunkCount - 1, device.RestoredChunks);
            Assert.AreEqual(2, backup.Calls.Count(c => c.Contains(bad)), "One try per pass.");

            // Other blocks can still be read; the bad one gives a read error, and can be read once the volume is back
            CollectionAssert.AreEqual(backup.Expected.AsSpan((int)(9 * MiB + 6 * MiB), 512).ToArray(), await ReadAsync(device, 9 * MiB + 6 * MiB, 512));
            Assert.ThrowsAsync<IOException>(() => ReadAsync(device, 9 * MiB + 5 * MiB, 512));
            backup.FailingItems[bad] = 0;
            CollectionAssert.AreEqual(backup.Expected.AsSpan((int)(9 * MiB + 5 * MiB), 512).ToArray(), await ReadAsync(device, 9 * MiB + 5 * MiB, 512));
            Assert.AreEqual(device.ChunkCount, device.RestoredChunks);
        }
    }

    [TestCase("disk.img")]
    [TestCase("disk.vhdx")]
    [TestCase("disk.vmdk")]
    public async Task Test_Device_WritesSurviveTheBackgroundRestore(string fileName)
    {
        if (fileName.EndsWith(".vmdk", StringComparison.Ordinal) && !Enum.IsDefined(typeof(ImageFormat), "Vmdk"))
            Assert.Ignore("This build has no VMDK support.");

        var (backup, device) = await CreateDeviceAsync(fileName);
        var expected = (byte[])backup.Expected.Clone();
        var written = Enumerable.Repeat((byte)0xEE, 64 * 1024).ToArray();
        var imagePath = device.ImagePath;

        await using (device)
        {
            // Across two blocks of partition 2 that are not restored yet
            await device.WriteAsync(9 * MiB + 5 * MiB - 32 * 1024, written, CancellationToken.None);
            written.CopyTo(expected, 9 * MiB + 5 * MiB - 32 * 1024);
            Assert.AreEqual(2, device.RestoredChunks, "The blocks are restored before the write.");

            var reports = new ConcurrentQueue<long>();
            await device.RestoreRemainingAsync(4, new SynchronousProgress(reports.Enqueue), CancellationToken.None, attempts: 3, retryDelay: TimeSpan.Zero);
            Assert.AreEqual(device.ChunkCount, reports.Last(), "The last report counts all blocks.");
            Assert.AreEqual(device.ChunkCount, device.RestoredChunks);

            AssertDiskEquals(expected, await ReadAsync(device, 0, (int)device.Size));

            // Every block was restored once
            var restoredPaths = backup.Calls.SelectMany(c => c).ToList();
            Assert.AreEqual(restoredPaths.Count, restoredPaths.Distinct().Count());
            Assert.AreEqual(15, restoredPaths.Count);
            Assert.IsTrue(backup.Calls.All(c => c.Length <= 4), "The background restore uses the batch size.");
        }

        // The image file is a complete restore once the device is closed
        using var image = new ImageFile(imagePath, imagePath, createNew: false, sparse: true, format: null);
        Assert.IsNull(await image.InitializeAsync(false, CancellationToken.None));
        var all = new byte[expected.Length];
        Assert.AreEqual(all.Length, await image.ReadBytesAsync(0, all, CancellationToken.None));
        AssertDiskEquals(expected, all);
        Assert.IsFalse(Directory.Exists(Path.Combine(_folder, "blocks")), "The restored blocks are removed.");
    }

    [Test]
    public async Task Test_Device_ExistingImageIsNotReplaced()
    {
        var path = Path.Combine(_folder, "disk.img");
        await File.WriteAllTextAsync(path, "keep");
        var backup = new FakeBackup();
        var ex = Assert.ThrowsAsync<UserInformationException>(() => BackupDiskDevice.CreateAsync(path, backup.Geometry,
            BackupDiskDevice.MapChunks(DiskRoot, backup.List(), backup.Geometry), backup.RestoreAsync, Path.Combine(_folder, "blocks"), false, CancellationToken.None));
        Assert.AreEqual("DiskImageExportImageExists", ex!.HelpID);
        Assert.AreEqual("keep", await File.ReadAllTextAsync(path));
    }

    [Test]
    public async Task Test_Device_OverNbd_WithQemuImg()
    {
        // qemu-img reads the disk through its own NBD client
        if (!HasLocalQemuImg())
            Assert.Ignore("qemu-img is not installed.");

        var (backup, device) = await CreateDeviceAsync();
        await using (device)
        await using (var server = StartServer(device))
        {
            var output = Path.Combine(_folder, "out.raw");
            var (code, text) = RunQemuImg("convert", "-f", "raw", "-O", "raw", $"nbd://127.0.0.1:{server.LocalEndpoint.Port}/disk", output);
            Assert.AreEqual(0, code, text);
            AssertDiskEquals(backup.Expected, await File.ReadAllBytesAsync(output));
        }
    }

    private static bool HasLocalQemuImg()
    {
        try
        {
            return RunQemuImg("--version").Code == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static (int Code, string Output) RunQemuImg(params string[] arguments)
    {
        var psi = new ProcessStartInfo("qemu-img", arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120_000))
        {
            process.Kill();
            return (-1, "qemu-img timed out");
        }
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    #endregion
}
