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
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Duplicati.Library.Compression.ZipCompression;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A block of a file that is already compressed, such as a zip file, is stored without
/// compression, also when it is moved into another volume later
/// </summary>
public class CompressionHintKeptTests : BasicSetupHelper
{
    private const int ZipFileSize = 30011;
    private const int TextFileSize = 20017;

    [Test]
    [TestCase("BuiltIn")]
    [TestCase("SharpCompress")]
    public void TheArchiveTellsHowAFileWasStored(string library)
    {
        var options = new Dictionary<string, string?> { ["zip-compression-library"] = library };
        var text = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("compressible text ", 1000)));
        var random = new byte[20000];
        new Random(42).NextBytes(random);

        using var ms = new MemoryStream();
        using (var zip = new FileArchiveZip(ms, ArchiveMode.Write, options))
        {
            foreach (var (name, hint, data) in new[] {
                ("stored", CompressionHint.Noncompressible, text),
                ("compressed", CompressionHint.Compressible, text),
                ("default", CompressionHint.Default, text),
                ("random", CompressionHint.Default, random),
            })
                using (var s = zip.CreateFile(name, hint, DateTime.UtcNow))
                    s.Write(data);
        }

        ms.Position = 0;
        using var reader = new FileArchiveZip(ms, ArchiveMode.Read, options);
        Assert.That(reader.GetCompressionHint("stored"), Is.EqualTo(CompressionHint.Noncompressible));
        Assert.That(reader.GetCompressionHint("compressed"), Is.EqualTo(CompressionHint.Compressible));
        Assert.That(reader.GetCompressionHint("default"), Is.EqualTo(CompressionHint.Compressible));
        // Random data did not shrink when it was compressed, so it is not compressed again
        Assert.That(reader.GetCompressionHint("random"), Is.EqualTo(CompressionHint.Noncompressible));
        Assert.That(reader.GetCompressionHint("missing"), Is.EqualTo(CompressionHint.Default));
    }

    private Dictionary<string, string?> Options()
    {
        var options = new Dictionary<string, string?>(TestOptions)
        {
            ["no-encryption"] = "true",
            ["dblock-size"] = "150kb",
            ["blocksize"] = "64kb",
            ["backup-test-samples"] = "0",
        };
        options.Remove("passphrase");
        return options;
    }

    /// <summary>
    /// Writes files named .zip and .txt with the same, very compressible, content pattern
    /// </summary>
    private void WriteFiles(string folder, int count)
    {
        Directory.CreateDirectory(folder);
        for (var i = 0; i < count; i++)
        {
            var line = Encoding.ASCII.GetBytes($"file {i} has the same line again and again\n");
            File.WriteAllBytes(Path.Combine(folder, $"archive{i}.zip"), Enumerable.Range(0, ZipFileSize).Select(x => line[x % line.Length]).ToArray());
            File.WriteAllBytes(Path.Combine(folder, $"notes{i}.txt"), Enumerable.Range(0, TextFileSize).Select(x => line[x % line.Length]).ToArray());
        }
    }

    /// <summary>
    /// Lists the data blocks of the files in all block volumes, and whether each is stored without compression
    /// </summary>
    private List<(long Size, bool Stored)> DataBlocks()
    {
        var blocks = new List<(long, bool)>();
        foreach (var volume in Directory.GetFiles(TARGETFOLDER, "*.dblock.zip"))
        {
            using var zip = ZipFile.OpenRead(volume);
            blocks.AddRange(zip.Entries
                .Where(x => x.Length == ZipFileSize || x.Length == TextFileSize)
                .Select(x => (x.Length, x.CompressedLength == x.Length)));
        }
        return blocks;
    }

    private void AssertZipBlocksStoredAndTextBlocksCompressed(int zipCount, int textCount)
    {
        var blocks = DataBlocks();
        var zipBlocks = blocks.Where(x => x.Size == ZipFileSize).ToList();
        var textBlocks = blocks.Where(x => x.Size == TextFileSize).ToList();
        Assert.That(zipBlocks, Has.Count.EqualTo(zipCount));
        Assert.That(textBlocks, Has.Count.EqualTo(textCount));
        Assert.That(zipBlocks.Count(x => !x.Stored), Is.Zero, "Blocks of .zip files are stored without compression");
        Assert.That(textBlocks.Count(x => x.Stored), Is.Zero, "Blocks of other files are compressed");
    }

    [Test]
    public async Task BlocksMovedAtTheEndOfABackupKeepTheirCompression()
    {
        // Each compressor fills a volume of its own, and the volumes that are not full
        // at the end are merged into one, which moves blocks from one volume into another
        WriteFiles(DATAFOLDER, 20);
        var options = Options();
        options["concurrency-compressors"] = "4";
        options["dblock-size"] = "10mb";

        using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        AssertZipBlocksStoredAndTextBlocksCompressed(20, 20);
    }

    [Test]
    public async Task BlocksMovedByCompactKeepTheirCompression()
    {
        WriteFiles(DATAFOLDER, 20);
        var options = Options();
        options["concurrency-compressors"] = "1";

        using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // Removing the text files and half of the zip files leaves the volumes half used, so compact rewrites them
        foreach (var file in Directory.GetFiles(DATAFOLDER, "*.txt"))
            File.Delete(file);
        for (var i = 0; i < 20; i += 2)
            File.Delete(Path.Combine(DATAFOLDER, $"archive{i}.zip"));
        options["keep-versions"] = "1";
        options["no-auto-compact"] = "true";
        using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        options.Remove("no-auto-compact");
        options["threshold"] = "5";
        using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
        {
            var result = await c.CompactAsync();
            Assert.That(result.DeletedFileCount, Is.GreaterThan(0), "Compact rewrote volumes");
        }

        AssertZipBlocksStoredAndTextBlocksCompressed(10, 0);
    }
}
