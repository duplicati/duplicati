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
using Duplicati.Library.Main.Operation.Backup;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Windows reports the files of a WSL file system without the hidden attribute, so a name that
/// starts with a dot is taken as hidden there, as Linux does (issue #5590)
/// </summary>
[TestFixture]
public class WslHiddenFilesTests
{
    [TestCase(@"\\wsl.localhost\Ubuntu\home\user\.bashrc")]
    [TestCase(@"\\wsl.localhost\Ubuntu\home\user\.cache\")]
    [TestCase(@"\\WSL.LOCALHOST\Ubuntu\home\user\.config\app\.env")]
    [TestCase(@"\\wsl$\Ubuntu\home\user\.profile")]
    public void ADotFileOnAWslShareIsHidden(string path)
    {
        Assert.That(FileEnumerationProcess.AddHiddenForWslDotFile(path, FileAttributes.Normal), Is.EqualTo(FileAttributes.Normal | FileAttributes.Hidden));
        Assert.That(FileEnumerationProcess.AddHiddenForWslDotFile(path, FileAttributes.Directory), Is.EqualTo(FileAttributes.Directory | FileAttributes.Hidden));
    }

    [TestCase(@"\\wsl.localhost\Ubuntu\home\user\notes.txt")]
    [TestCase(@"\\wsl.localhost\Ubuntu\home\.user\notes.txt", Description = "Only the name of the entry itself counts; a hidden parent is excluded with the folder")]
    [TestCase(@"\\wsl.localhost\Ubuntu\")]
    [TestCase(@"\\server\share\.bashrc", Description = "Other shares keep the attributes their server reports")]
    [TestCase(@"C:\Users\user\.bashrc")]
    [TestCase("/home/user/.bashrc", Description = "On Linux and macOS the attributes already say so")]
    public void OtherPathsKeepTheirAttributes(string path)
    {
        Assert.That(FileEnumerationProcess.AddHiddenForWslDotFile(path, FileAttributes.Normal), Is.EqualTo(FileAttributes.Normal));
    }
}
