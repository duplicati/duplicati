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
using System.Threading.Tasks;
using Duplicati.Library.Main;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest
{
    /// <summary>
    /// The compression module can be changed on an existing backup, so a restore can need
    /// volumes that are compressed with different modules
    /// </summary>
    public class RestoreMixedCompressionTests : BasicSetupHelper
    {
        [Test]
        [Category("RestoreHandler")]
        [TestCase("zip", "tzstd", null)]
        [TestCase("zip", "tzstd", "zip")]
        [TestCase("zip", "tzstd", "tzstd")]
        [TestCase("tzstd", "zip", null)]
        public async Task VolumesOfBothModulesAreRestoredAsync(string firstModule, string secondModule, string? restoreModule)
        {
            await BackupAsync("first.bin", 1, firstModule);
            await Task.Delay(1100);
            await BackupAsync("second.bin", 2, secondModule);

            Assert.That(Directory.GetFiles(TARGETFOLDER, $"*.dblock.{firstModule}*"), Is.Not.Empty);
            Assert.That(Directory.GetFiles(TARGETFOLDER, $"*.dblock.{secondModule}*"), Is.Not.Empty);

            var options = BuildOptions(restoreModule);
            options["restore-path"] = RESTOREFOLDER;
            options["restore-with-local-blocks"] = "false";
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.RestoreAsync(["*"]));

            TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, false, "Restore");
        }

        private Dictionary<string, string?> BuildOptions(string? compressionModule)
        {
            var options = new Dictionary<string, string?>(TestOptions);
            options.Remove("compression-module");
            if (compressionModule != null)
                options["compression-module"] = compressionModule;
            return options;
        }

        private async Task BackupAsync(string filename, int seed, string compressionModule)
        {
            var data = new byte[50 * 1024];
            new Random(seed).NextBytes(data);
            File.WriteAllBytes(Path.Combine(DATAFOLDER, filename), data);

            using var c = new Controller("file://" + TARGETFOLDER, BuildOptions(compressionModule), null);
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        }
    }
}
