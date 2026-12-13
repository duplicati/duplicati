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
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The server shows the number of versions, and the size and number of files at the
/// destination, from the statistics of the last operation. Deleting versions collected
/// them before it deleted any (issue #8294).
/// </summary>
[TestFixture]
public class DeleteVersionCountTests : BasicSetupHelper
{
    /// <summary>
    /// Makes three versions, changing a file each time
    /// </summary>
    private async Task<Dictionary<string, string?>> BackupThreeVersionsAsync()
    {
        var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
        for (var n = 0; n < 3; n++)
        {
            File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), $"version {n}");
            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
            await Task.Delay(1100);
        }
        return options;
    }

    private static IParsedBackendStatistics Statistics(IDeleteResults result)
        => (IParsedBackendStatistics)(result.BackendStatistics ?? throw new AssertionException("Expected backend statistics after delete."));

    /// <summary>
    /// Checks that the size and the number of files match what the destination holds
    /// </summary>
    private void AssertDestinationStatistics(IDeleteResults result)
    {
        var files = Directory.GetFiles(TARGETFOLDER);
        Assert.That(Statistics(result).KnownFileCount, Is.EqualTo(files.Length));
        Assert.That(Statistics(result).KnownFileSize, Is.EqualTo(files.Sum(x => new FileInfo(x).Length)));
    }

    [Test]
    [Category("Targeted")]
    [TestCase(true)]
    [TestCase(false)]
    public async Task DeletingVersionsReportsTheVersionsLeftAsync(bool noAutoCompact)
    {
        var options = await BackupThreeVersionsAsync();
        options["version"] = "1,2";
        options["no-auto-compact"] = noAutoCompact ? "true" : "false";

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var result = await c.DeleteAsync();
        TestUtils.AssertResults(result);

        Assert.That(Directory.GetFiles(TARGETFOLDER, "*.dlist.*"), Has.Length.EqualTo(1));
        Assert.That(Statistics(result).BackupListCount, Is.EqualTo(1));
        Assert.That(Statistics(result).KnownFilesets, Is.EqualTo(1));
        AssertDestinationStatistics(result);
    }

    [Test]
    [Category("Targeted")]
    public async Task ADryRunReportsAllVersionsAsync()
    {
        var options = await BackupThreeVersionsAsync();
        options["version"] = "1,2";
        options["dry-run"] = "true";

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var result = await c.DeleteAsync();
        TestUtils.AssertResults(result);

        Assert.That(Directory.GetFiles(TARGETFOLDER, "*.dlist.*"), Has.Length.EqualTo(3));
        Assert.That(Statistics(result).BackupListCount, Is.EqualTo(3));
        Assert.That(Statistics(result).KnownFilesets, Is.EqualTo(3));
        AssertDestinationStatistics(result);
    }
}
