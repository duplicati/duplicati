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

using System.IO;
using System.Threading.Tasks;
using Duplicati.CommandLine.SourceTool.Commands;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
public class SourceToolDownloadTests
{
    /// <summary>
    /// A file that is overwritten by a shorter one must not keep the end of the old file
    /// </summary>
    [Test]
    [Category("SourceTool")]
    public async Task OverwritingALongerFileLeavesOnlyTheDownloadedContentAsync()
    {
        using var source = new Library.Utility.TempFolder();
        using var destination = new Library.Utility.TempFolder();
        await File.WriteAllTextAsync(Path.Combine(source, "file.txt"), "new");
        var target = Path.Combine(destination, "file.txt");
        await File.WriteAllTextAsync(target, "the old and longer content");

        var exitCode = await Download.Create()
            .Parse(["file://" + (string)source, "--destination", destination, "--overwrite"])
            .InvokeAsync();

        Assert.That(exitCode, Is.EqualTo(0));
        Assert.That(await File.ReadAllTextAsync(target), Is.EqualTo("new"));
    }
}
