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
using Duplicati.Library.Logging;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// Setting the label of a backup version stores it in the local database, except in a dry run
    /// </summary>
    public class SetVersionLabelTests : BasicSetupHelper
    {
        [Test]
        [Category("VersionLabel")]
        [TestCase(true)]
        [TestCase(false)]
        public async Task ADryRunDoesNotStoreTheLabel_Async(bool dryrun)
        {
            var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
            File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "content");
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]).ConfigureAwait(false));

            using (var c = new Controller("file://" + TARGETFOLDER, new Dictionary<string, string?>(options)
            {
                ["version"] = "0",
                ["version-name"] = "before the upgrade",
                ["dry-run"] = dryrun ? "true" : "false"
            }, null))
            {
                var results = await c.SetVersionLabelAsync().ConfigureAwait(false);
                TestUtils.AssertResults(results);
                Assert.That(results.Label, Is.EqualTo("before the upgrade"), "The results should say which label is meant");
            }

            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            {
                var label = (await c.ListAsync().ConfigureAwait(false)).Filesets.Single().Label;
                if (dryrun)
                    Assert.That(label, Is.Null.Or.Empty, "A dry run should not store the label");
                else
                    Assert.That(label, Is.EqualTo("before the upgrade"));
            }
        }

        /// <summary>
        /// A backup that finds no changes creates no version, so the version it would be a copy of gets the
        /// name. A name that version already has is kept, and a dry run changes nothing and says so.
        /// </summary>
        [Test]
        [Category("VersionLabel")]
        [TestCase(true)]
        [TestCase(false)]
        public async Task ABackupWithoutChangesNamesTheLatestVersion_Async(bool dryrun)
        {
            var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
            var messages = new List<string>();
            async Task<string[]> BackupAsync(string name, bool dryrunBackup)
            {
                messages.Clear();
                using (Log.StartScope(x => { if (x.Id is { } id) lock (messages) messages.Add(id); }, x => x.Id != null && x.Id.Contains("VersionName")))
                using (var c = new Controller("file://" + TARGETFOLDER, new Dictionary<string, string?>(options)
                {
                    ["version-name"] = name,
                    ["dry-run"] = dryrunBackup ? "true" : "false"
                }, null))
                    TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]).ConfigureAwait(false));

                using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                    return (await c.ListAsync().ConfigureAwait(false)).Filesets.OrderBy(x => x.Version).Select(x => x.Label ?? "").ToArray();
            }

            File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "content");
            Assert.That(await BackupAsync("", false), Is.EqualTo(new[] { "" }));
            var labels = await BackupAsync("before the upgrade", dryrun);
            if (dryrun)
            {
                Assert.That(labels.Last(), Is.Empty, "A dry run should not store the name");
                Assert.That(messages, Has.No.Member("VersionNameSetOnLatestVersion"), "A dry run should not report the name as set");
                return;
            }

            Assert.That(labels, Is.EqualTo(new[] { "before the upgrade" }));
            Assert.That(messages, Is.EqualTo(new[] { "VersionNameSetOnLatestVersion" }));
            Assert.That(await BackupAsync("after the upgrade", false), Is.EqualTo(new[] { "before the upgrade" }), "The version keeps the name it has");
            Assert.That(messages, Is.EqualTo(new[] { "VersionNameNotUsed" }));
        }
    }
}
