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
using System.Linq;
using System.Text;
using Duplicati.Library.Common.IO;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The text form of file names whose bytes are not valid UTF-8 (issue #6621)
/// </summary>
[TestFixture]
public class RawFileNameTests
{
    private static byte[] Bytes(params int[] values) => values.Select(x => (byte)x).ToArray();

    [Test]
    public void EveryByteStringMapsBackToItself()
    {
        var random = new Random(6621);
        for (var n = 0; n < 200_000; n++)
        {
            var raw = new byte[random.Next(1, 12)];
            for (var k = 0; k < raw.Length; k++)
                // Mostly bytes above 0x7F, and the lead and continuation bytes of U+EF80 to U+EFFF
                raw[k] = random.Next(4) switch
                {
                    0 => (byte)random.Next(0x20, 0x7F),
                    1 => 0xEE,
                    2 => (byte)random.Next(0xBE, 0xC0),
                    _ => (byte)random.Next(0x80, 0x100)
                };

            var text = RawFileName.Encode(raw);
            Assert.That(RawFileName.Decode(text), Is.EqualTo(raw), "Bytes " + Convert.ToHexString(raw));
            Assert.That(RawFileName.Encode(RawFileName.Decode(text)), Is.EqualTo(text), "Bytes " + Convert.ToHexString(raw));
        }
    }

    [TestCase("plain.txt")]
    [TestCase("Müller.txt")]
    [TestCase("日本語.txt")]
    [TestCase("emoji \U0001F600.txt")]
    [TestCase("cygwin  name")]
    public void AValidNameKeepsItsText(string name)
    {
        Assert.That(RawFileName.Encode(Encoding.UTF8.GetBytes(name)), Is.EqualTo(name));
        Assert.That(RawFileName.HasEscapes(name), Is.False);
        Assert.That(RawFileName.FromLegacy(name), Is.EqualTo(name));
    }

    [Test]
    public void BytesThatAreNotUtf8BecomeEscapes()
    {
        var latin1 = RawFileName.Encode(Bytes('M', 0xFC, 'l', 'l', 'e', 'r'));
        var other = RawFileName.Encode(Bytes('M', 0xF6, 'l', 'l', 'e', 'r'));

        Assert.That(latin1, Is.EqualTo("Mller"));
        Assert.That(other, Is.EqualTo("Mller"));
        Assert.That(RawFileName.HasEscapes(latin1), Is.True);
    }

    [Test]
    public void ARealCharacterInTheEscapeRangeIsWrittenByteByByte()
    {
        var real = "Mller";
        var text = RawFileName.Encode(Encoding.UTF8.GetBytes(real));

        Assert.That(text, Is.EqualTo("Mller"));
        Assert.That(text, Is.Not.EqualTo(RawFileName.Encode(Bytes('M', 0xFC, 'l', 'l', 'e', 'r'))), "It must not collide with the Latin-1 name");
        Assert.That(Encoding.UTF8.GetString(RawFileName.Decode(text)), Is.EqualTo(real));
    }

    [Test]
    public void ALegacyNameKeepsTheMeaningOfItsCharacters()
    {
        // An older version wrote a real U+EFFC as it is, which now would mean the byte 0xFC
        Assert.That(RawFileName.FromLegacy("/data/Mller"), Is.EqualTo("/data/Mller"));
    }

    [Test]
    public void EveryUtf16NameMapsBackToItselfAndKeepsItsWtf8Bytes()
    {
        var random = new Random(6621);
        for (var n = 0; n < 200_000; n++)
        {
            var chars = new char[random.Next(1, 10)];
            for (var k = 0; k < chars.Length; k++)
                chars[k] = (char)(random.Next(5) switch
                {
                    0 => random.Next(0x20, 0x7F),
                    1 => random.Next(0xD800, 0xDC00),
                    2 => random.Next(0xDC00, 0xE000),
                    3 => random.Next(0xEF70, 0xF000),
                    _ => random.Next(0x20, 0x10000)
                });

            var name = new string(chars);
            var text = RawFileName.EncodeUtf16(name);
            Assert.That(RawFileName.DecodeUtf16(text), Is.EqualTo(name));
            Assert.That(new UTF8Encoding(false, true).GetByteCount(text), Is.GreaterThan(0), "The text must be valid Unicode");
            Assert.That(RawFileName.Encode(RawFileName.Decode(text)), Is.EqualTo(text), "Linux must read the text as the same name");
        }
    }

    [Test]
    public void AnUnpairedSurrogateIsWrittenByteByByte()
    {
        Assert.That(RawFileName.EncodeUtf16("a\uD800.txt"), Is.EqualTo("a\uEFED\uEFA0\uEF80.txt"));
        Assert.That(RawFileName.EncodeUtf16("a\uDC01"), Is.EqualTo("a\uEFED\uEFB0\uEF81"));
        Assert.That(RawFileName.EncodeUtf16("a\uEFFC"), Is.EqualTo(RawFileName.FromLegacy("a\uEFFC")), "A real character has the same form on all systems");
        Assert.That(RawFileName.EncodeUtf16("emoji \U0001F600.txt"), Is.EqualTo("emoji \U0001F600.txt"));
    }

    [TestCase("M\uEFFCller.txt", TestName = "ABackupFromLinuxWithALatin1Name")]
    [TestCase("\uEFED\uEFA0", TestName = "APartOfASurrogate")]
    [TestCase("\uEFE3\uEF81\uEF82", TestName = "ACharacterThatIsNotWrittenByteByByte")]
    public void BytesWithoutAUtf16FormAreLeftAsTheyAre(string text)
        => Assert.That(RawFileName.DecodeUtf16(text), Is.EqualTo(text));

    [Test]
    public void TwoSurrogatesWrittenApartDoNotBecomeAPair()
        => Assert.That(RawFileName.DecodeUtf16("\uEFED\uEFA0\uEFBD\uEFED\uEFB8\uEF80"), Is.EqualTo("\uD83D\uEFED\uEFB8\uEF80"));

    [Test]
    public void TheMonoUnixFormMapsBothWays()
    {
        var text = "/data/Dr/Mller";
        var unix = RawFileName.ToMonoForm(text);

        Assert.That(unix, Is.EqualTo("/data/D\0ör/M\0üller"));
        Assert.That(RawFileName.FromUnix(unix), Is.EqualTo(text));
        Assert.That(RawFileName.ToMonoForm("/data/plain"), Is.EqualTo("/data/plain"));
        Assert.That(RawFileName.FromUnix("/data/Müller"), Is.EqualTo("/data/Müller"));
    }

    [Test]
    public void TheCreationTimeOfANameInTheEscapeRangeIsReadAndWrittenOnMacOS()
    {
        if (!OperatingSystem.IsMacOS())
            Assert.Ignore("Only macOS lets the creation time be set");

        using var temp = new Duplicati.Library.Utility.TempFolder();
        // A real U+EFFC is written byte by byte, so its text form holds escapes
        var file = System.IO.Path.Combine(temp, "Mller.txt");
        var folder = System.IO.Path.Combine(temp, "Dirname");
        System.IO.File.WriteAllText(file, "data");
        System.IO.Directory.CreateDirectory(folder);

        var fileText = System.IO.Path.Combine(temp, RawFileName.Encode(Encoding.UTF8.GetBytes("Mller.txt")));
        var folderText = System.IO.Path.Combine(temp, RawFileName.Encode(Encoding.UTF8.GetBytes("Dirname")));
        Assert.That(RawPathIO.IsRaw(fileText), Is.True);
        Assert.That(RawPathIO.IsRaw(folderText), Is.True);

        var created = new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var written = new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var io = SystemIO.IO_OS;

        io.FileSetLastWriteTimeUtc(new PathString(fileText), written);
        io.FileSetCreationTimeUtc(new PathString(fileText), created);
        io.DirectorySetLastWriteTimeUtc(new PathString(folderText), written);
        io.DirectorySetCreationTimeUtc(new PathString(folderText), created);

        Assert.That(System.IO.File.GetCreationTimeUtc(file), Is.EqualTo(created));
        Assert.That(System.IO.File.GetLastWriteTimeUtc(file), Is.EqualTo(written));
        Assert.That(System.IO.Directory.GetCreationTimeUtc(folder), Is.EqualTo(created));
        Assert.That(System.IO.Directory.GetLastWriteTimeUtc(folder), Is.EqualTo(written));

        // The backup reads the birth time, not the older of the status change and last write times
        Assert.That(io.FileGetCreationTimeUtc(new PathString(fileText)), Is.EqualTo(created));
        Assert.That(io.GetCreationTimeUtc(new PathString(folderText)), Is.EqualTo(created));
    }
}
