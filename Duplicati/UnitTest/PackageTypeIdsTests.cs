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
using Duplicati.Library.AutoUpdater;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// macOS package type ids used the .NET runtime identifier prefix <c>osx</c> and now use <c>macos</c>.
    /// These tests pin that installations and manifests with either prefix still find each other.
    /// </summary>
    [TestFixture]
    [Category("PackageTypeIds")]
    public class PackageTypeIdsTests
    {
        [TestCase("osx-arm64-gui.dmg", "macos-arm64-gui.dmg")]
        [TestCase("OSX-x64-cli.pkg", "macos-x64-cli.pkg")]
        [TestCase("macos-x64-agent.pkg", "macos-x64-agent.pkg")]
        [TestCase("linux-x64-gui.zip", "linux-x64-gui.zip")]
        [TestCase("win-x64-gui.msi", "win-x64-gui.msi")]
        [TestCase("debug", "debug")]
        [TestCase("", "")]
        public void LegacyMacOSPrefixIsNormalized(string id, string expected)
            => Assert.AreEqual(expected, PackageTypeIds.Normalize(id));

        [TestCase("osx-arm64-gui.dmg", "macos-arm64-gui.dmg", true)]
        [TestCase("macos-arm64-gui.dmg", "OSX-ARM64-GUI.DMG", true)]
        [TestCase("macos-arm64-gui.dmg", "macos-arm64-gui.dmg", true)]
        [TestCase("macos-arm64-gui.dmg", "macos-x64-gui.dmg", false)]
        [TestCase("osx-arm64-gui.dmg", "macos-arm64-gui.pkg", false)]
        [TestCase("linux-x64-gui.zip", "macos-x64-gui.zip", false)]
        public void LegacyAndCurrentMacOSIdsAreEquivalent(string a, string b, bool expected)
            => Assert.AreEqual(expected, PackageTypeIds.AreEquivalent(a, b));

        [Test]
        public void NullIdsAreOnlyEquivalentToNull()
        {
            Assert.IsTrue(PackageTypeIds.AreEquivalent(null, null));
            Assert.IsFalse(PackageTypeIds.AreEquivalent(null, "macos-arm64-gui.dmg"));
            Assert.IsFalse(PackageTypeIds.AreEquivalent("osx-arm64-gui.dmg", null));
        }

        [TestCase("osx-arm64-gui.dmg", "macos-arm64-gui.dmg")]
        [TestCase("macos-arm64-gui.dmg", "osx-arm64-gui.dmg")]
        [TestCase("macos-arm64-gui.dmg", "macos-arm64-gui.dmg")]
        public void FindPackageMatchesEitherMacOSPrefix(string installed, string published)
        {
            var info = CreateUpdateInfo(published, "linux-x64-gui.zip");

            var package = info.FindPackage(installed);

            Assert.IsNotNull(package);
            Assert.AreEqual(published, package!.PackageTypeId);
        }

        [Test]
        public void FindPackageDoesNotMatchAnotherMacOSArchitecture()
        {
            var info = CreateUpdateInfo("macos-x64-gui.dmg");

            Assert.IsNull(info.FindPackage("osx-arm64-gui.dmg"));
        }

        private static UpdateInfo CreateUpdateInfo(params string[] packageTypeIds)
            => new(2, "https://example.com/incompatible", "Test", "2.4.3.0", DateTime.UtcNow, "canary", null, null, 2,
                Array.ConvertAll(packageTypeIds, id => new PackageEntry(["https://example.com/" + id], 1, "", "", id)),
                "https://example.com/download");
    }
}
