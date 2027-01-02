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

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// A list of files has the listed versions, newest first, and for each path its sizes in the same order:
    /// the command line prints each size next to the version at the same place. The sizes used to come
    /// oldest first, so each version was shown with the size of another one.
    /// </summary>
    [Category("Targeted")]
    public class ListSizesFollowVersionsTests : BasicSetupHelper
    {
        private string Source => Path.Combine(DATAFOLDER, "src") + Path.DirectorySeparatorChar;

        private string Item(string name) => Path.Combine(Source, name);

        private async Task BackUpThreeVersionsAsync(Dictionary<string, string?> options)
        {
            // a.txt is 10, 25 and then 40 bytes; gone.txt is only in the oldest version and new.txt only in the newest
            File.WriteAllBytes(Item("a.txt"), new byte[10]);
            File.WriteAllBytes(Item("gone.txt"), new byte[7]);
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([Source]));

            // Backup versions are told apart by their time in seconds
            await Task.Delay(1500);
            File.WriteAllBytes(Item("a.txt"), new byte[25]);
            File.Delete(Item("gone.txt"));
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([Source]));

            await Task.Delay(1500);
            File.WriteAllBytes(Item("a.txt"), new byte[40]);
            File.WriteAllBytes(Item("new.txt"), new byte[3]);
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([Source]));
        }

        /// <summary>
        /// The size of each path in each version, by pairing the sizes with the listed versions as the command line does.
        /// </summary>
        private static Dictionary<string, Dictionary<long, long>> SizesByVersion(IListResults result)
        {
            var filesets = result.Filesets.ToArray();
            Assert.AreEqual(3, filesets.Length, "There should be three versions");
            CollectionAssert.AreEqual(new long[] { 0, 1, 2 }, filesets.Select(x => x.Version).ToArray(), "The versions should be listed newest first");
            Assert.That(filesets[0].Time, Is.GreaterThan(filesets[1].Time));
            Assert.That(filesets[1].Time, Is.GreaterThan(filesets[2].Time));

            return result.Files.ToDictionary(
                x => x.Path,
                // A listing over all versions reports the sizes of every file
                x => filesets.Zip(x.Sizes!).ToDictionary(v => v.First.Version, v => v.Second));
        }

        private void AssertSizes(Dictionary<string, Dictionary<long, long>> sizes)
        {
            CollectionAssert.AreEqual(new long[] { 40, 25, 10 }, new[] { 0L, 1, 2 }.Select(v => sizes[Item("a.txt")][v]).ToArray(), "a.txt");
            CollectionAssert.AreEqual(new long[] { -1, -1, 7 }, new[] { 0L, 1, 2 }.Select(v => sizes[Item("gone.txt")][v]).ToArray(), "gone.txt");
            CollectionAssert.AreEqual(new long[] { 3, -1, -1 }, new[] { 0L, 1, 2 }.Select(v => sizes[Item("new.txt")][v]).ToArray(), "new.txt");
        }

        [Test]
        public async Task TheSizesOfAFileFollowTheListedVersions()
        {
            Directory.CreateDirectory(Source);
            var options = new Dictionary<string, string?>(TestOptions) { ["all-versions"] = "true" };
            await BackUpThreeVersionsAsync(options);

            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            AssertSizes(SizesByVersion(await c.ListAsync("*")));
        }

        [Test]
        public async Task TheSizesInAFolderFollowTheListedVersions()
        {
            Directory.CreateDirectory(Source);
            var options = new Dictionary<string, string?>(TestOptions) { ["all-versions"] = "true" };
            await BackUpThreeVersionsAsync(options);

            options["list-folder-contents"] = "true";
            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            AssertSizes(SizesByVersion(await c.ListAsync(Source)));
        }
    }
}
