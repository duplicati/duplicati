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

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// With --keep-versions-with-label, the options that remove old versions leave the versions that have a label
    /// </summary>
    public class KeepVersionsWithLabelTests : BasicSetupHelper
    {
        /// <summary>
        /// The label of the oldest version in the tests
        /// </summary>
        private const string LABEL = "year-end closing";

        /// <summary>
        /// Makes three versions, the oldest with a label, that are all more than a second old
        /// </summary>
        /// <param name="options">The options of the backup</param>
        private async Task MakeThreeVersionsAsync(Dictionary<string, string> options)
        {
            for (var i = 0; i < 3; i++)
            {
                File.WriteAllText(Path.Combine(DATAFOLDER, $"file{i}.txt"), new string((char)('a' + i), 10000));
                var backupOptions = new Dictionary<string, string>(options);
                if (i == 0)
                    backupOptions["version-name"] = LABEL;

                using (var c = new Controller("file://" + TARGETFOLDER, backupOptions, null))
                    TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]).ConfigureAwait(false));

                // The versions are told apart by their time, in seconds
                await Task.Delay(1500).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Lists the labels of the versions, newest first
        /// </summary>
        /// <param name="options">The options of the backup</param>
        /// <returns>The label of each version, or null where there is none</returns>
        private async Task<string?[]> LabelsAsync(Dictionary<string, string> options)
        {
            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            return (await c.ListAsync().ConfigureAwait(false)).Filesets.OrderBy(x => x.Version).Select(x => string.IsNullOrEmpty(x.Label) ? null : x.Label).ToArray();
        }

        [Test]
        [Category("VersionLabel")]
        [TestCase("keep-versions", "1", false)]
        [TestCase("keep-versions", "1", true)]
        [TestCase("keep-time", "1s", false)]
        [TestCase("keep-time", "1s", true)]
        [TestCase("retention-policy", "2s:1s", false)]
        [TestCase("retention-policy", "2s:1s", true)]
        [TestCase("keep-size", "1b", false)]
        [TestCase("keep-size", "1b", true)]
        public async Task AVersionWithALabelIsOnlyRemovedWithoutTheOption_Async(string option, string value, bool keepLabelled)
        {
            var options = new Dictionary<string, string>(TestOptions) { ["no-encryption"] = "true" };
            await MakeThreeVersionsAsync(options).ConfigureAwait(false);
            Assert.That(await LabelsAsync(options).ConfigureAwait(false), Is.EqualTo(new[] { null, null, LABEL }));

            using (var c = new Controller("file://" + TARGETFOLDER, new Dictionary<string, string>(options)
            {
                [option] = value,
                ["keep-versions-with-label"] = keepLabelled ? "true" : "false"
            }, null))
                Assert.That((await c.DeleteAsync().ConfigureAwait(false)).Errors, Is.Empty);

            // The newest version is always left
            Assert.That(await LabelsAsync(options).ConfigureAwait(false), Is.EqualTo(keepLabelled ? new[] { null, LABEL } : new string?[] { null }));
        }

        [Test]
        [Category("VersionLabel")]
        public async Task AVersionWithALabelIsRemovedWhenItIsNamed_Async()
        {
            var options = new Dictionary<string, string>(TestOptions) { ["no-encryption"] = "true" };
            await MakeThreeVersionsAsync(options).ConfigureAwait(false);

            using (var c = new Controller("file://" + TARGETFOLDER, new Dictionary<string, string>(options)
            {
                ["version"] = "2",
                ["keep-versions-with-label"] = "true"
            }, null))
                Assert.That((await c.DeleteAsync().ConfigureAwait(false)).Errors, Is.Empty);

            Assert.That(await LabelsAsync(options).ConfigureAwait(false), Is.EqualTo(new string?[] { null, null }));
        }
    }
}
