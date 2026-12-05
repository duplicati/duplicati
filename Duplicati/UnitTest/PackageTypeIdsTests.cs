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

using Duplicati.Library.AutoUpdater;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
public class PackageTypeIdsTests
{
    [Test]
    public void NormalizeLegacyMacOSPrefix()
    {
        Assert.That(
            PackageTypeIds.Normalize("osx-arm64-gui.dmg"),
            Is.EqualTo("macos-arm64-gui.dmg"));
        Assert.That(
            PackageTypeIds.Normalize("OSX-x64-cli.pkg"),
            Is.EqualTo("macos-x64-cli.pkg"));
    }

    [Test]
    public void MatchLegacyAndCurrentMacOSIds()
    {
        Assert.That(
            PackageTypeIds.Equals("osx-arm64-gui.dmg", "macos-arm64-gui.dmg"),
            Is.True);
        Assert.That(
            PackageTypeIds.Equals("macos-arm64-gui.dmg", "macos-x64-gui.dmg"),
            Is.False);
        Assert.That(
            PackageTypeIds.Equals("linux-x64-gui.zip", "linux-x64-gui.zip"),
            Is.True);
    }
}
