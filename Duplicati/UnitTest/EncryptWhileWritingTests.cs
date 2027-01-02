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
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A volume is encrypted while it is written, so it is not first written to the temporary folder without encryption (#2816)
/// </summary>
[TestFixture]
[NonParallelizable]
public class EncryptWhileWritingTests : BasicSetupHelper
{
    private const int BLOCKSIZE = 10 * 1024;

    private Dictionary<string, string?> CreateOptions(params (string Key, string Value)[] extra)
    {
        var options = new Dictionary<string, string?>(TestOptions) { ["blocksize"] = "10kb", ["dblock-size"] = "200kb" };
        foreach (var (key, value) in extra)
            options[key] = value;
        return options;
    }

    /// <summary>
    /// Creates blocks, where every other one can be compressed
    /// </summary>
    private static List<(string Hash, byte[] Data)> CreateBlocks(int count)
    {
        var rnd = new Random(42);
        using var hasher = HashFactory.CreateHasher("SHA256");
        return Enumerable.Range(0, count).Select(i =>
        {
            var data = new byte[BLOCKSIZE - i];
            if (i % 2 == 0)
                rnd.NextBytes(data);
            else
                Array.Fill(data, (byte)i);
            return (Convert.ToBase64String(hasher.ComputeHash(data)), data);
        }).ToList();
    }

    private static async Task AddBlocksAsync(BlockVolumeWriter writer, List<(string Hash, byte[] Data)> blocks)
    {
        foreach (var (hash, data) in blocks)
            await writer.AddBlockAsync(hash, data, 0, data.Length, CompressionHint.Default);
    }

    private static void AssertBlocks(string compressionModule, string file, Options options, List<(string Hash, byte[] Data)> blocks)
    {
        using var reader = new BlockVolumeReader(compressionModule, file, options);
        Assert.That(reader.Blocks.Select(x => x.Key), Is.EquivalentTo(blocks.Select(x => x.Hash)));
        var buffer = new byte[BLOCKSIZE];
        foreach (var (hash, data) in blocks)
        {
            var size = reader.ReadBlock(hash, buffer);
            Assert.That(buffer.AsSpan(0, size).SequenceEqual(data), Is.True, hash);
        }
    }

    /// <summary>
    /// Reads the flags and the compressed size of each entry from the headers in front of the data.
    /// A reader that recovers a file without its end depends on them.
    /// </summary>
    private static List<(string Name, ushort Flags, uint Size)> ReadLocalHeaders(byte[] zip)
    {
        var result = new List<(string, ushort, uint)>();
        var pos = 0;
        while (BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(pos)) == 0x04034b50)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(pos + 18));
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(pos + 26));
            var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(pos + 28));
            var name = Encoding.UTF8.GetString(zip, pos + 30, nameLength);
            if (size == uint.MaxValue)
                size = (uint)BinaryPrimitives.ReadUInt64LittleEndian(zip.AsSpan(pos + 30 + nameLength + 4 + 8));
            result.Add((name, BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(pos + 6)), size));
            pos += 30 + nameLength + extraLength + (int)size;
        }
        return result;
    }

    [TestCase("zip", "BuiltIn")]
    [TestCase("zip", "SharpCompress")]
    [TestCase("tzstd", "")]
    [Category("Encryption")]
    public async Task TheVolumeIsTheSameAsOneEncryptedAfterwards(string module, string library)
    {
        var rawOptions = CreateOptions(("compression-module", module));
        if (library != "")
            rawOptions["zip-compression-library"] = library;
        var options = new Options(rawOptions!);
        Assert.That(options.CompressionModule, Is.EqualTo(module));
        var blocks = CreateBlocks(30);

        using var plain = new BlockVolumeWriter(options);
        using var encrypted = new BlockVolumeWriter(options, encryptWhileWriting: true);
        await AddBlocksAsync(plain, blocks);
        await AddBlocksAsync(encrypted, blocks);
        // The size decides when the volume is full. In a tzstd volume the times of the
        // entries are compressed too, so the size differs a little for each volume.
        Assert.That(encrypted.Filesize, Is.EqualTo(plain.Filesize).Within(module == "tzstd" ? 100 : 0));
        plain.Close();
        encrypted.Close();

        Assert.That(plain.IsEncrypted, Is.False);
        Assert.That(encrypted.IsEncrypted, Is.True);
        Assert.That(File.ReadAllBytes(encrypted.LocalFilename).Take(3), Is.EqualTo("AES"u8.ToArray()));

        using var decrypted = new TempFile();
        using (var encryption = EncryptionLoader.GetModule("aes", options.Passphrase, options.RawOptions)!)
            encryption.Decrypt(encrypted.LocalFilename, decrypted);

        AssertBlocks(module, plain.LocalFilename, options, blocks);
        AssertBlocks(module, decrypted, options, blocks);
        if (module == "zip")
        {
            var expected = ReadLocalHeaders(File.ReadAllBytes(plain.LocalFilename));
            Assert.That(expected, Has.Count.EqualTo(blocks.Count + 1));
            Assert.That(ReadLocalHeaders(File.ReadAllBytes(decrypted)), Is.EqualTo(expected));
        }
    }

    /// <summary>
    /// The library drops the end of data that is written in parts and fills whole AES blocks, and the file still
    /// decrypts without an error. The first write leaves a part of a block, and the next ones fill it.
    /// </summary>
    [TestCase("2")]
    [TestCase("3")]
    [Category("Encryption")]
    public void DataWrittenInPartsIsEncryptedCompletely(string version)
    {
        using var encryption = EncryptionLoader.GetModule("aes", "x", new Dictionary<string, string?> { ["aes-version"] = version, ["aes-v3-iterations"] = "10000" })!;
        var rnd = new Random(1);
        foreach (var sizes in new int[][] { [5, 11], [5, 27, 16], [20000, 12], [1, 40000, 7], [16384, 3, 13], [7], [16], [], [100, 100, 101] }
            .Concat(Enumerable.Range(0, 40).Select(_ => Enumerable.Range(0, rnd.Next(1, 20)).Select(_ => rnd.Next(1, 300)).ToArray())))
        {
            var data = new byte[sizes.Sum()];
            rnd.NextBytes(data);
            using var encrypted = new MemoryStream();
            using (var stream = encryption.Encrypt(encrypted))
            {
                var offset = 0;
                foreach (var size in sizes)
                {
                    stream.Write(data, offset, size);
                    offset += size;
                }
            }

            using var decrypted = new MemoryStream();
            using (var source = new MemoryStream(encrypted.ToArray()))
                encryption.Decrypt(source, decrypted);
            Assert.That(decrypted.ToArray(), Is.EqualTo(data), string.Join("+", sizes));
        }
    }

    [TestCase("no-encryption", "true")]
    [TestCase("encryption-module", "gpg")]
    [TestCase("dry-run", "true")]
    [Category("Encryption")]
    public void OtherVolumesAreNotEncryptedWhileWriting(string option, string value)
    {
        using var writer = new BlockVolumeWriter(new Options(CreateOptions((option, value))!), encryptWhileWriting: true);
        writer.Close();
        Assert.That(writer.IsEncrypted, Is.False);
        Assert.That(File.ReadAllBytes(writer.LocalFilename).Take(2), Is.EqualTo("PK"u8.ToArray()));
    }

    [Test]
    [Category("Encryption")]
    public void WhatIsPassedOnCannotBeChanged()
    {
        var target = new MemoryStream();
        using var stream = new EntryBufferStream(target);
        stream.Write([1, 2, 3]);
        stream.Position = 1;
        stream.WriteByte(9);
        Assert.That(target.Length, Is.Zero);
        stream.Commit();
        Assert.That(target.ToArray(), Is.EqualTo(new byte[] { 1, 9, 3 }));
        Assert.That(stream.Position, Is.EqualTo(3));
        Assert.That(stream.Length, Is.EqualTo(3));
        Assert.Throws<IOException>(() => stream.Position = 2);
        stream.Seek(0, SeekOrigin.End);
        stream.WriteByte(4);
        stream.Dispose();
        Assert.That(target.ToArray(), Is.EqualTo(new byte[] { 1, 9, 3, 4 }));
    }

    [TestCase("zip", "aes")]
    [TestCase("tzstd", "aes")]
    [TestCase("zip", "none")]
    [Category("Encryption")]
    public async Task ABackupWithPartialVolumesIsCompactedAndRestored(string compression, string encryption)
    {
        // Several compressors each leave a partial volume, and these are merged at the end
        var options = CreateOptions(("compression-module", compression), ("concurrency-compressors", "4"), ("keep-versions", "1"), ("threshold", "5"), ("full-remote-verification", "true"));
        if (encryption == "none")
            options["no-encryption"] = "true";

        var rnd = new Random(7);
        void WriteFiles(int from)
        {
            for (var i = from; i < 12; i++)
            {
                var data = new byte[70000 + i * 1000];
                rnd.NextBytes(data);
                File.WriteAllBytes(Path.Combine(DATAFOLDER, $"f{i}"), data);
            }
        }

        WriteFiles(0);
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        WriteFiles(4);
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
        {
            var result = await c.BackupAsync([DATAFOLDER]);
            TestUtils.AssertResults(result);
            Assert.That(result.CompactResults?.UploadedFileCount, Is.GreaterThan(0), "The compact did not write a volume");
        }

        foreach (var file in Directory.GetFiles(TARGETFOLDER))
        {
            using var stream = File.OpenRead(file);
            var start = new byte[3];
            stream.ReadExactly(start);
            Assert.That(start.SequenceEqual("AES"u8.ToArray()), Is.EqualTo(encryption == "aes"), file);
        }

        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.TestAsync(long.MaxValue));

        using (var c = new Controller("file://" + TARGETFOLDER, new Dictionary<string, string?>(options) { ["restore-path"] = RESTOREFOLDER }, null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));
        TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, false, "Restore");
    }
}
