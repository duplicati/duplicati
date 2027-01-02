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

namespace Duplicati.UnitTest;

/// <summary>
/// A backup with --auto-recreate-missing-db recreates a missing local database from the
/// destination before it runs, as after importing a backup configuration (issue #5932)
/// </summary>
[TestFixture]
public class AutoRecreateMissingDbTests : BasicSetupHelper
{
    private string Target => "file://" + TARGETFOLDER;

    private Dictionary<string, string?> Options(bool autoRecreate)
    {
        var options = new Dictionary<string, string?>(TestOptions);
        if (autoRecreate)
            options["auto-recreate-missing-db"] = "true";
        return options;
    }

    private async Task<int> VersionCountAsync()
    {
        using var c = new Controller(Target, Options(false), null);
        var filesets = await c.ListFilesetsAsync();
        return filesets.Filesets.Count();
    }

    [Test]
    public async Task AMissingDatabaseIsRecreatedBeforeTheBackup()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "first");
        using (var c = new Controller(Target, Options(false), null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        File.Delete(DBFILE);
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "second, longer");

        using (var c = new Controller(Target, Options(true), null))
        {
            var results = await c.BackupAsync([DATAFOLDER]);
            TestUtils.AssertResults(results);
            Assert.That(results.RepairResults, Is.Not.Null, "The database should be recreated by the backup");
        }

        Assert.That(File.Exists(DBFILE), Is.True);
        Assert.That(await VersionCountAsync(), Is.EqualTo(2), "The recreated database should keep the earlier version");
    }

    /// <summary>
    /// A backup that stops on the unknown remote files leaves the empty database it created.
    /// Setting the option after that, as the error message suggests, has to recreate the database too.
    /// </summary>
    [Test]
    public async Task AnEmptyDatabaseLeftByAStoppedBackupIsRecreated()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "first");
        using (var c = new Controller(Target, Options(false), null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        var remoteFiles = Directory.GetFiles(TARGETFOLDER).Select(Path.GetFileName).ToArray();
        File.Delete(DBFILE);

        using (var c = new Controller(Target, Options(false), null))
            Assert.That(async () => await c.BackupAsync([DATAFOLDER]), Throws.Exception.With.Message.Contains("remote files, but the local database is empty"));

        Assert.That(File.Exists(DBFILE), Is.True, "The stopped backup should leave the empty database, which is the case this test covers");
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "second, longer");

        using (var c = new Controller(Target, Options(true), null))
        {
            var results = await c.BackupAsync([DATAFOLDER]);
            TestUtils.AssertResults(results);
            Assert.That(results.RepairResults, Is.Not.Null, "The empty database should be recreated by the backup");
        }

        Assert.That(Directory.GetFiles(TARGETFOLDER).Select(Path.GetFileName), Is.SupersetOf(remoteFiles), "The recreate should not remove any remote file");
        Assert.That(await VersionCountAsync(), Is.EqualTo(2), "The recreated database should keep the earlier version");
    }

    /// <summary>
    /// A database that knows remote files is not recreated, also when the destination has more of them
    /// </summary>
    [Test]
    public async Task ADatabaseWithRemoteFilesIsNotRecreated()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "first");
        using (var c = new Controller(Target, Options(true), null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "second, longer");
        using (var c = new Controller(Target, Options(true), null))
        {
            var results = await c.BackupAsync([DATAFOLDER]);
            TestUtils.AssertResults(results);
            Assert.That(results.RepairResults, Is.Null);
        }

        Assert.That(await VersionCountAsync(), Is.EqualTo(2));
    }

    /// <summary>
    /// Without the option, the backup stops as before
    /// </summary>
    [Test]
    public async Task WithoutTheOptionTheBackupStops()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "first");
        using (var c = new Controller(Target, Options(false), null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        File.Delete(DBFILE);

        using (var c = new Controller(Target, Options(false), null))
            Assert.That(async () => await c.BackupAsync([DATAFOLDER]), Throws.Exception.With.Message.Contains("remote files, but the local database is empty"));
    }

    /// <summary>
    /// An empty destination is a new backup, which needs no recreate
    /// </summary>
    [Test]
    public async Task ANewBackupIsMadeAsBefore()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "first");

        using (var c = new Controller(Target, Options(true), null))
        {
            var results = await c.BackupAsync([DATAFOLDER]);
            TestUtils.AssertResults(results);
            Assert.That(results.RepairResults, Is.Null);
        }

        Assert.That(await VersionCountAsync(), Is.EqualTo(1));
    }
}
