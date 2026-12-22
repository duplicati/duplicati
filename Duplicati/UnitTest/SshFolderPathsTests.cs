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

using Duplicati.Library.Backend;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// With --ssh-relative-path the destination is relative to the folder the server starts in, but the
/// missing folders were created from the root of the server.
/// </summary>
[TestFixture]
[Category("Backend")]
public class SshFolderPathsTests
{
    [TestCase("/home/user")]
    [TestCase("/home/user/")]
    public void ARelativePathStartsInTheInitialDirectory(string initialDirectory)
        => Assert.That(SSHv2.GetFolderPaths("backup/job/", initialDirectory), Is.EqualTo(new[] { "/home/user/backup", "/home/user/backup/job" }));

    [Test]
    public void TheInitialDirectoryCanBeTheRoot()
        => Assert.That(SSHv2.GetFolderPaths("backup/", "/"), Is.EqualTo(new[] { "/backup" }));

    [Test]
    public void AnAbsolutePathStartsInTheRoot()
        => Assert.That(SSHv2.GetFolderPaths("/backup//job/", null), Is.EqualTo(new[] { "/backup", "/backup/job" }));
}
