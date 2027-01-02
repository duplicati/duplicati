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
using System.Text;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A backup on Linux keeps file names whose bytes are not valid UTF-8, and a restore writes
/// them back with the same bytes (issue #6621)
/// </summary>
[TestFixture]
[Platform("Linux")]
public class RawFileNameBackupTests : BasicSetupHelper
{
    private static byte[] Name(string ascii, params (int Index, byte Value)[] bytes)
    {
        var result = Encoding.ASCII.GetBytes(ascii);
        foreach (var (index, value) in bytes)
            result[index] = value;
        return result;
    }

    /// <summary>The files, by the bytes of their path below the data folder, and their content</summary>
    private static readonly (byte[] Path, string Content)[] Files =
    {
        // Two names that .NET lists as the same "M�ller.txt"
        (Name("M_ller.txt", (1, 0xFC)), "latin-1 u"),
        (Name("M_ller.txt", (1, 0xF6)), "latin-1 o"),
        // A file in a folder whose name is not valid UTF-8
        (Name("D_r/in_.txt", (1, 0xF6), (6, 0xE4)), "inner"),
        // A real name with a character in the range used for bytes
        (Encoding.UTF8.GetBytes("real.txt"), "private use"),
        // A valid name, which keeps its text
        (Encoding.UTF8.GetBytes("Müller.txt"), "utf-8")
    };

    /// <summary>A symbolic link whose name and target are not valid UTF-8</summary>
    private static readonly (byte[] Path, byte[] Target) Link = (Name("L_nk", (1, 0xFC)), Name("M_ller.txt", (1, 0xFC)));

    private static string TextPath(string root, byte[] path)
        => Path.Combine(root, RawFileName.Encode(path));

    [Test]
    public async Task NamesThatAreNotUtf8AreBackedUpAndRestoredWithTheirBytes()
    {
        try
        {
            foreach (var (path, content) in Files)
            {
                var full = TextPath(DATAFOLDER, path);
                RawPathIO.CreateDirectory(Path.GetDirectoryName(full)!);
                using var fs = RawPathIO.Create(full);
                fs.Write(Encoding.UTF8.GetBytes(content));
            }
            SystemIO.IO_OS.CreateSymlink(new PathString(TextPath(DATAFOLDER, Link.Path)), new PathString(RawFileName.Encode(Link.Target)), false);

            var options = new Dictionary<string, string?>(TestOptions) { ["restore-path"] = RESTOREFOLDER };
            using (var c = new Controller("file://" + TARGETFOLDER, TestOptions, null))
            {
                var results = await c.BackupAsync([DATAFOLDER]);
                Assert.That(results.Errors, Is.Empty);
                Assert.That(results.Warnings, Is.Empty, "Two names that .NET lists alike are no longer the same path");
                Assert.That(results.AddedFiles, Is.EqualTo(Files.Length), "The link is not counted as a file");
            }

            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            {
                var results = await c.RestoreAsync(null);
                Assert.That(results.Errors, Is.Empty);
                Assert.That(results.Warnings, Is.Empty);
            }

            // Listed by find, so the check does not use the code under test
            var expected = Files.Select(x => x.Path).Append(Link.Path).Append(Name("D_r", (1, 0xF6))).Select(Convert.ToHexString).Order().ToList();
            Assert.That(ListWithFind(RESTOREFOLDER).Select(Convert.ToHexString).Order().ToList(), Is.EqualTo(expected));

            foreach (var (path, content) in Files)
            {
                using var fs = RawPathIO.OpenRead(TextPath(RESTOREFOLDER, path));
                Assert.That(new StreamReader(fs).ReadToEnd(), Is.EqualTo(content), RawFileName.Encode(path));
            }
            Assert.That(SystemIO.IO_OS.GetSymlinkTarget(new PathString(TextPath(RESTOREFOLDER, Link.Path))), Is.EqualTo(RawFileName.Encode(Link.Target)));
        }
        finally
        {
            // .NET cannot delete these names, so the cleanup of the base class would fail
            foreach (var folder in new[] { DATAFOLDER, RESTOREFOLDER })
                if (Directory.Exists(folder))
                {
                    RawPathIO.DeleteDirectory(folder, true);
                    Directory.CreateDirectory(folder);
                }
        }
    }

    [Test]
    public async Task ALinkToAFolderWithANameThatIsNotUtf8IsBackedUp()
    {
        // .NET cannot examine the link under the name it lists, so it would list the link as a file,
        // while the raw listing sees a folder. The folder holds no other name that .NET cannot list.
        var link = Name("L_nk", (1, 0xFC));
        try
        {
            Directory.CreateDirectory(Path.Combine(DATAFOLDER, "target"));
            File.WriteAllText(Path.Combine(DATAFOLDER, "target", "file.txt"), "content");
            SystemIO.IO_OS.CreateSymlink(new PathString(TextPath(DATAFOLDER, link)), new PathString("target"), true);

            var options = new Dictionary<string, string?>(TestOptions) { ["restore-path"] = RESTOREFOLDER };
            using (var c = new Controller("file://" + TARGETFOLDER, TestOptions, null))
            {
                var results = await c.BackupAsync([DATAFOLDER]);
                Assert.That(results.Errors, Is.Empty);
                Assert.That(results.Warnings, Is.Empty);
            }

            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            {
                var results = await c.RestoreAsync(null);
                Assert.That(results.Errors, Is.Empty);
                Assert.That(results.Warnings, Is.Empty);
            }

            var expected = new[] { link, "target"u8.ToArray(), "target/file.txt"u8.ToArray() }.Select(Convert.ToHexString).Order().ToList();
            Assert.That(ListWithFind(RESTOREFOLDER).Select(Convert.ToHexString).Order().ToList(), Is.EqualTo(expected));
            Assert.That(SystemIO.IO_OS.GetSymlinkTarget(new PathString(TextPath(RESTOREFOLDER, link))), Is.EqualTo("target"));
        }
        finally
        {
            foreach (var folder in new[] { DATAFOLDER, RESTOREFOLDER })
                if (Directory.Exists(folder))
                {
                    RawPathIO.DeleteDirectory(folder, true);
                    Directory.CreateDirectory(folder);
                }
        }
    }

    /// <summary>
    /// Returns the bytes of the paths below a folder, as find lists them
    /// </summary>
    private static List<byte[]> ListWithFind(string folder)
    {
        var psi = new ProcessStartInfo("find", [folder, "-mindepth", "1", "-printf", "%P\\0"]) { RedirectStandardOutput = true };
        using var process = Process.Start(psi)!;
        using var output = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(output);
        process.WaitForExit();

        var result = new List<byte[]>();
        var start = 0;
        var bytes = output.ToArray();
        for (var i = 0; i < bytes.Length; i++)
            if (bytes[i] == 0)
            {
                result.Add(bytes[start..i]);
                start = i + 1;
            }
        return result;
    }
}
