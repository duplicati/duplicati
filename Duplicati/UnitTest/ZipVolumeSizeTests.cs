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
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Duplicati.Library.Compression.ZipCompression;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The size of a volume that is being written includes the list of entries that is
/// written at the end, so a volume with many small blocks does not get larger than asked for
/// </summary>
[TestFixture]
public class ZipVolumeSizeTests : BasicSetupHelper
{
    [TestCase("BuiltIn")]
    [TestCase("SharpCompress")]
    [Category("Compression")]
    public void TheSizeIncludesTheEntriesThatAreWrittenAtTheEnd(string library)
    {
        const int entries = 2000;
        using var target = new MemoryStream();
        long expected;
        using (var zip = new FileArchiveZip(target, ArchiveMode.Write, new System.Collections.Generic.Dictionary<string, string?> { ["zip-compression-library"] = library }))
        {
            for (var i = 0; i < entries; i++)
                using (var entry = zip.CreateFile(Convert.ToBase64String(SHA256.HashData(BitConverter.GetBytes(i))), CompressionHint.Noncompressible, DateTime.UtcNow))
                    entry.Write(new byte[10]);

            expected = zip.Size + zip.FlushBufferSize;
        }

        Assert.That(target.Length, Is.LessThanOrEqualTo(expected), "The finished archive is larger than the size it reported");
        Assert.That(expected - target.Length, Is.LessThanOrEqualTo(entries * 64), "The reported size is far too large");
    }

    [Test]
    [Category("Targeted")]
    public async Task AVolumeWithManySmallBlocksStaysBelowTheVolumeSizeAsync()
    {
        const long volumeSize = 1024 * 1024;
        var options = TestOptions;
        options["blocksize"] = "1kb";
        options["dblock-size"] = "1mb";
        options["no-encryption"] = "true";
        options.Remove("passphrase");

        File.WriteAllBytes(Path.Combine(DATAFOLDER, "a"), RandomNumberGenerator.GetBytes(3 * 1024 * 1024));
        using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        var sizes = Directory.GetFiles(TARGETFOLDER, "*.dblock.*").Select(x => new FileInfo(x).Length).ToArray();
        Assert.That(sizes, Has.Length.GreaterThan(1));
        Assert.That(sizes.Max(), Is.LessThanOrEqualTo(volumeSize + 1024), "Only the headers of the last block may be above the volume size");
    }
}
