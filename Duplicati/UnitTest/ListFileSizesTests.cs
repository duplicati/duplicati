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
using Duplicati.Library.Main;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// A list of files gives each path the size it had in each of the listed versions,
    /// and -1 where the path is a folder or is not in that version. The restore tree in the UI shows these sizes.
    /// </summary>
    [Category("Targeted")]
    public class ListFileSizesTests : BasicSetupHelper
    {
        private string Source => Path.Combine(DATAFOLDER, "src") + Path.DirectorySeparatorChar;

        private string Item(string name) => Path.Combine(Source, name);

        private async Task BackUpTwoVersionsAsync(Dictionary<string, string?> options)
        {
            Directory.CreateDirectory(Path.Combine(Source, "sub"));
            File.WriteAllBytes(Item("a.txt"), new byte[10]);
            File.WriteAllBytes(Item("gone.txt"), new byte[7]);
            File.WriteAllBytes(Path.Combine(Source, "sub", "s.txt"), new byte[5]);
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([Source]));

            // Backup versions are told apart by their time in seconds
            await Task.Delay(1500);

            File.WriteAllBytes(Item("a.txt"), new byte[25]);
            File.Delete(Item("gone.txt"));
            File.WriteAllBytes(Item("new.txt"), new byte[3]);
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([Source]));
        }

        /// <summary>
        /// The sizes of each path in the two listed versions, smallest first, as the order of the versions is not checked here.
        /// </summary>
        private static Dictionary<string, long[]> SizesByPath(Duplicati.Library.Interface.IListResults result)
        {
            Assert.AreEqual(2, result.Filesets.Count(), "There should be two versions");
            // A list of files over versions reports a size for each version
            return result.Files.ToDictionary(x => x.Path, x => x.Sizes!.Order().ToArray());
        }

        [Test]
        public async Task EachFileHasItsSizeInEachVersion()
        {
            var options = new Dictionary<string, string?>(TestOptions) { ["all-versions"] = "true" };
            await BackUpTwoVersionsAsync(options);

            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            var sizes = SizesByPath(await c.ListAsync("*"));

            CollectionAssert.AreEqual(new long[] { 10, 25 }, sizes[Item("a.txt")]);
            CollectionAssert.AreEqual(new long[] { -1, 7 }, sizes[Item("gone.txt")]);
            CollectionAssert.AreEqual(new long[] { -1, 3 }, sizes[Item("new.txt")]);
            CollectionAssert.AreEqual(new long[] { 5, 5 }, sizes[Path.Combine(Source, "sub", "s.txt")]);
            CollectionAssert.AreEqual(new long[] { -1, -1 }, sizes[Item("sub") + Path.DirectorySeparatorChar]);
        }

        [Test]
        public async Task EachEntryOfAFolderHasItsSizeInEachVersion()
        {
            var options = new Dictionary<string, string?>(TestOptions) { ["all-versions"] = "true" };
            await BackUpTwoVersionsAsync(options);

            options["list-folder-contents"] = "true";
            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            var sizes = SizesByPath(await c.ListAsync(Source));

            CollectionAssert.AreEquivalent(
                new[] { Item("a.txt"), Item("gone.txt"), Item("new.txt"), Item("sub") + Path.DirectorySeparatorChar },
                sizes.Keys,
                "The folder should list its files and its sub folder");
            CollectionAssert.AreEqual(new long[] { 10, 25 }, sizes[Item("a.txt")]);
            CollectionAssert.AreEqual(new long[] { -1, 7 }, sizes[Item("gone.txt")]);
            CollectionAssert.AreEqual(new long[] { -1, 3 }, sizes[Item("new.txt")]);
            CollectionAssert.AreEqual(new long[] { -1, -1 }, sizes[Item("sub") + Path.DirectorySeparatorChar]);
        }
    }
}
