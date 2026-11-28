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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Endpoints.V1;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests for listing the parents of a UNC path with the filesystem endpoint.
/// The UI lists every parent of a path such as \\server\share\folder, including \\ and \\server\,
/// which are not folders (issue #8062).
/// </summary>
[TestFixture]
[Category("IO")]
public class FilesystemUncRootTests
{
    /// <summary>
    /// Lists a path the way the /api/v1/filesystem endpoint does
    /// </summary>
    /// <param name="path">The path to list</param>
    /// <returns>The listed entries</returns>
    private static List<TreeNodeDto> List(string path)
    {
        var execute = typeof(Filesystem).GetMethod("Execute", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("The filesystem endpoint has no Execute method");
        try
        {
            // The database connection is only read for the root and for plugin paths
            return ((IEnumerable<TreeNodeDto>)execute.Invoke(null, [null, path, false, false])!).ToList();
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw ex.InnerException;
        }
    }

    [Test]
    [Platform("Win")]
    [TestCase(@"\\")]
    [TestCase(@"\\localhost")]
    [TestCase(@"\\localhost\")]
    public void TheParentsOfAShareListAsEmpty(string path)
    {
        Assert.That(List(path), Is.Empty);
    }

    [Test]
    [Platform("Win")]
    public void AFolderStillLists()
    {
        var folder = Path.Combine(Path.GetTempPath(), "dup-unc-root-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "a.txt"), "a");
            Assert.That(List(folder).Select(x => x.text), Is.EqualTo(new[] { "a.txt" }));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [TestCase(@"\\", ExpectedResult = true)]
    [TestCase(@"\\server", ExpectedResult = true)]
    [TestCase(@"\\server\", ExpectedResult = true)]
    [TestCase(@"\\?\UNC\", ExpectedResult = true)]
    [TestCase(@"\\?\unc\server\", ExpectedResult = true)]
    [TestCase(@"\\server\share", ExpectedResult = false)]
    [TestCase(@"\\server\share\", ExpectedResult = false)]
    [TestCase(@"\\server\share\folder\", ExpectedResult = false)]
    [TestCase(@"\\?\UNC\server\share\", ExpectedResult = false)]
    [TestCase(@"\\?\C:\", ExpectedResult = false)]
    [TestCase(@"\\.\PhysicalDrive0", ExpectedResult = false)]
    [TestCase(@"C:\", ExpectedResult = false)]
    [TestCase(@"/home/", ExpectedResult = false)]
    public bool APathWithoutAShareIsFound(string path)
        => Filesystem.IsUncPathWithoutShare(path);
}
