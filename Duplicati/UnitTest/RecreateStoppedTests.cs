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
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A recreate that is asked to stop ends between two files. The database it leaves has the filelists
/// read so far and none of their blocks, and checking it reported every file as broken, with the advice
/// to purge them (#8255).
/// </summary>
public class RecreateStoppedTests : BasicSetupHelper
{
    [Test]
    [Category("Targeted")]
    public async Task StoppingARecreateRemovesTheIncompleteDatabaseAsync()
    {
        var options = TestOptions;
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), new string('a', 5000));
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // Remote file names have a resolution of one second
        await Task.Delay(2000);
        File.WriteAllText(Path.Combine(DATAFOLDER, "b.txt"), new string('b', 5000));
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        File.Delete(DBFILE);

        // Stop once the first filelist is in the database
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
        {
            var stopped = false;
            using (Library.Logging.Log.StartScope(e =>
            {
                if (!stopped && e.FormattedMessage.Contains("Processing filelist volume 1 of 2"))
                {
                    stopped = true;
                    c.StopAsync().GetAwaiter().GetResult();
                }
            }))
            {
                var ex = Assert.ThrowsAsync<UserInformationException>(() => c.RepairAsync());
                Assert.That(stopped, Is.True, "The recreate was not stopped");
                Assert.That(ex!.HelpID, Is.EqualTo("RecreateStopped"));
            }
        }

        Assert.That(File.Exists(DBFILE), Is.False, "The incomplete database was left in place");

        // Running the repair again recreates the whole database
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
        {
            TestUtils.AssertResults(await c.RepairAsync());
            var list = await c.ListAsync();
            Assert.That(list.Filesets.Count(), Is.EqualTo(2));
        }
    }
}
