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
using System.Threading.Tasks;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Main;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// The first backup to a destination has nothing to fall back on: no file list is at the
/// destination yet when it fails. Running the backup again has to pick up from what did
/// arrive and end with a complete backup. Reported for Storj as issue #4832; the tests use
/// a backend that fails on demand, so they cover what the engine does, for any destination.
/// </summary>
[TestFixture]
[Category("Disruption")]
public class FirstBackupInterruptedTests : BasicSetupHelper
{
    /// <summary>
    /// The number of data volumes that arrive before the connection is lost
    /// </summary>
    private const int VolumesBeforeFailure = 2;

    [SetUp]
    public void SetUp()
        => DeterministicErrorBackend.ErrorGenerator = null;

    [TearDown]
    public void TearDown()
        => DeterministicErrorBackend.ErrorGenerator = null;

    /// <summary>
    /// How the connection fails during the first backup
    /// </summary>
    public enum Failure
    {
        /// <summary>One upload fails before anything of it arrives</summary>
        UploadDoesNotArrive,
        /// <summary>One upload arrives, but the answer does not come back</summary>
        UploadArrivesWithoutAnswer,
        /// <summary>From one upload on, nothing gets through, also not the clean-up</summary>
        ConnectionStaysDown
    }

    [Test]
    public async Task TheBackupRunsAgainAfterTheFirstOneFailedMidway([Values] Failure failure)
    {
        var options = TestOptions.Expand(new
        {
            number_of_retries = 0,
            dblock_size = "500kb",
            // One upload at a time, so the same upload fails in every run
            asynchronous_upload_limit = 1
        });

        // Enough data for several volumes
        var random = new Random(4832);
        for (var i = 0; i < 12; i++)
        {
            var data = new byte[300 * 1024];
            random.NextBytes(data);
            File.WriteAllBytes(Path.Combine(DATAFOLDER, $"file-{i}.bin"), data);
        }

        BackendLoader.AddBackend(new DeterministicErrorBackend());
        var target = new DeterministicErrorBackend().ProtocolKey + "://" + TARGETFOLDER;

        var dblocksStarted = 0;
        var connectionLost = false;
        DeterministicErrorBackend.ErrorGenerator = (action, remotename) =>
        {
            if (connectionLost && failure == Failure.ConnectionStaysDown)
                return true;

            if (!remotename.Contains(".dblock."))
                return false;

            if (action == DeterministicErrorBackend.BackendAction.PutBefore)
                dblocksStarted++;

            var failNow = dblocksStarted == VolumesBeforeFailure + 1 && !connectionLost
                && action == (failure == Failure.UploadArrivesWithoutAnswer
                    ? DeterministicErrorBackend.BackendAction.PutAfter
                    : DeterministicErrorBackend.BackendAction.PutBefore);

            if (failNow)
                connectionLost = true;
            return failNow;
        };

        // The first backup fails; it may throw or report the error in its results
        Exception? thrown = null;
        var reportedErrors = 0;
        try
        {
            using var c = new Controller(target, options, null);
            reportedErrors = (await c.BackupAsync([DATAFOLDER])).Errors.Count();
        }
        catch (Exception ex)
        {
            thrown = ex;
        }

        Assert.That(connectionLost, Is.True, "The upload that was to fail did not happen");
        Assert.That(thrown != null || reportedErrors > 0, Is.True, "The first backup did not report the failed upload");
        Assert.That(Directory.EnumerateFiles(TARGETFOLDER, "*.dlist.*"), Is.Empty, "The first backup was to fail before its file list was uploaded");
        Assert.That(Directory.EnumerateFiles(TARGETFOLDER, "*.dblock.*").Count(), Is.GreaterThanOrEqualTo(VolumesBeforeFailure), "Some volumes were to arrive before the failure");

        // The connection is back
        DeterministicErrorBackend.ErrorGenerator = null;

        using (var c = new Controller(target, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        Assert.That(Directory.EnumerateFiles(TARGETFOLDER, "*.dlist.*").Count(), Is.GreaterThanOrEqualTo(1), "The second backup uploads a file list");

        using (var c = new Controller(target, options.Expand(new { full_remote_verification = true }), null))
            TestUtils.AssertResults(await c.TestAsync(long.MaxValue));

        using (var c = new Controller(target, options.Expand(new { restore_path = RESTOREFOLDER }), null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));

        TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, false, "The restored files");

        // The destination alone is enough: the database can be made again from it
        File.Delete(DBFILE);
        using (var c = new Controller(target, options, null))
            TestUtils.AssertResults(await c.RepairAsync());

        using (var c = new Controller(target, options, null))
        {
            var list = await c.ListAsync();
            TestUtils.AssertResults(list);
            Assert.That(list.Filesets.Count(), Is.GreaterThanOrEqualTo(1));
        }
    }
}
