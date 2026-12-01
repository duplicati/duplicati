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
using System.Threading.Tasks;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The synchronous reads and writes of a temporary file stream go to the file directly, and
/// behave as the asynchronous ones
/// </summary>
public class TempFileStreamTests
{
    private static byte[] Data() => Enumerable.Range(0, 300_000).Select(i => (byte)(i * 31 + 7)).ToArray();

    [Test]
    public void SynchronousWritesAndReadsGiveTheSameData()
    {
        var data = Data();
        string path;
        using (var stream = TempFileStream.Create())
        {
            path = stream.Path;
            for (var i = 0; i < data.Length; i += 4096)
                stream.Write(data, i, Math.Min(4096, data.Length - i));
            Assert.That(stream.Length, Is.EqualTo(data.Length));

            // A read in the middle, after a seek
            stream.Position = 1000;
            var part = new byte[500];
            Assert.That(stream.Read(part, 0, part.Length), Is.EqualTo(part.Length));
            Assert.That(part, Is.EqualTo(data.Skip(1000).Take(500).ToArray()));

            // The rest, into an offset of the buffer, until the end
            stream.Position = 0;
            var read = new byte[data.Length + 10];
            var total = 0;
            int n;
            while ((n = stream.Read(read, 10 + total, Math.Min(7000, read.Length - 10 - total))) > 0)
                total += n;
            Assert.That(total, Is.EqualTo(data.Length));
            Assert.That(read.Skip(10).ToArray(), Is.EqualTo(data));
            Assert.That(stream.Read(read, 0, 10), Is.EqualTo(0), "nothing is read at the end");
        }

        Assert.That(File.Exists(path), Is.False, "the file is deleted with the stream");
    }

    [Test]
    public async Task SynchronousAndAsynchronousAccessMixAsync()
    {
        var data = Data();
        using var stream = TempFileStream.Create();
        stream.Write(data, 0, 100_000);
        await stream.WriteAsync(data, 100_000, data.Length - 100_000);

        stream.Position = 0;
        var first = new byte[150_000];
        var total = 0;
        while (total < first.Length)
            total += stream.Read(first, total, first.Length - total);
        var rest = new byte[data.Length - first.Length];
        total = 0;
        while (total < rest.Length)
            total += await stream.ReadAsync(rest, total, rest.Length - total);

        Assert.That(first.Concat(rest).ToArray(), Is.EqualTo(data));
    }
}
