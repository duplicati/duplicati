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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The journal has no entry for a file that is no longer locked, so a file that a backup could not
/// read was missing from all later versions until it was changed again. Reading the journal needs an
/// elevated process.
/// </summary>
public class UsnFailedFileRetryTests : BasicSetupHelper
{
    private Dictionary<string, string> Options => new(TestOptions)
    {
        ["usn-policy"] = "required",
        ["snapshot-policy"] = "off"
    };

    [SetUp]
    public void RequireTheJournal()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Ignore("The USN journal is Windows only");
        if (!IsElevated())
            Assert.Ignore("Reading the USN journal needs an elevated process");
    }

    [SupportedOSPlatform("windows")]
    private static bool IsElevated()
        => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private async Task<IBackupResults> BackupAsync()
    {
        using var c = new Controller("file://" + TARGETFOLDER, Options, null);
        return await c.BackupAsync([DATAFOLDER]);
    }

    private async Task<string[]> FilesInNewestVersionAsync()
    {
        using var c = new Controller("file://" + TARGETFOLDER, Options, null);
        return (await c.ListAsync("*")).Files.Select(x => x.Path).ToArray();
    }

    [Test]
    [Category("USN")]
    public async Task ALockedFileIsBackedUpWhenItIsNoLongerLocked([Values] bool otherFileChanged)
    {
        var other = Path.Combine(DATAFOLDER, "other.txt");
        var locked = Path.Combine(DATAFOLDER, "locked.txt");
        File.WriteAllText(other, "1");
        TestUtils.AssertResults(await BackupAsync());

        File.WriteAllText(locked, "locked");
        // Without another change there is nothing to upload, and the version is not kept
        if (otherFileChanged)
            File.WriteAllText(other, "22");

        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.That((await BackupAsync()).Warnings, Is.Not.Empty);
        Assert.That(await FilesInNewestVersionAsync(), Has.No.Member(locked));

        TestUtils.AssertResults(await BackupAsync());
        Assert.That(await FilesInNewestVersionAsync(), Is.SupersetOf(new[] { other, locked }));

        // It is kept when the journal has nothing more to tell about it
        File.WriteAllText(other, "333");
        TestUtils.AssertResults(await BackupAsync());
        Assert.That(await FilesInNewestVersionAsync(), Is.SupersetOf(new[] { other, locked }));
    }

    /// <summary>
    /// The journal position was also moved for the version before, although the changes were not in it
    /// </summary>
    [Test]
    [Category("USN")]
    [NonParallelizable]
    public async Task AChangeInAVersionThatWasNotUploadedIsBackedUp()
    {
        Library.DynamicLoader.BackendLoader.AddBackend(new DeterministicErrorBackend());
        var target = new DeterministicErrorBackend().ProtocolKey + "://" + TARGETFOLDER;
        var options = Options.Expand(new { disable_synthetic_filelist = true, number_of_retries = 0 });
        var changed = Path.Combine(DATAFOLDER, "changed.txt");
        var other = Path.Combine(DATAFOLDER, "other.txt");
        File.WriteAllText(other, "1");
        TestUtils.AssertResults(await BackupAsync());

        File.WriteAllText(changed, "changed");
        try
        {
            DeterministicErrorBackend.ErrorGenerator = (action, name) => action.IsPutOperation && name.Contains(".dlist.");
            using var c = new Controller(target, options, null);
            Assert.CatchAsync(() => c.BackupAsync([DATAFOLDER]));
        }
        finally
        {
            DeterministicErrorBackend.ErrorGenerator = null;
        }

        File.WriteAllText(other, "22");
        using (var c = new Controller(target, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        Assert.That(await FilesInNewestVersionAsync(), Is.SupersetOf(new[] { other, changed }));
    }

    /// <summary>
    /// A file that stays locked must not hold the journal position back, or every backup reads a
    /// longer part of the journal until it no longer reaches back to the position
    /// </summary>
    [Test]
    [Category("USN")]
    public async Task ALockedFileDoesNotHoldBackTheJournalPosition()
    {
        var other = Path.Combine(DATAFOLDER, "other.txt");
        var locked = Path.Combine(DATAFOLDER, "locked.txt");
        File.WriteAllText(other, "1");
        TestUtils.AssertResults(await BackupAsync());
        var position = JournalPosition();

        // Nothing else is changed, so the version is not kept
        File.WriteAllText(locked, "locked");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.That((await BackupAsync()).Warnings, Is.Not.Empty);
            Assert.That(JournalPosition(), Is.GreaterThan(position));

            // The journal has nothing more to tell about the file, but it is still examined
            Assert.That((await BackupAsync()).Warnings, Is.Not.Empty);
        }

        TestUtils.AssertResults(await BackupAsync());
        Assert.That(await FilesInNewestVersionAsync(), Is.SupersetOf(new[] { other, locked }));
    }

    /// <summary>
    /// Reads the journal position stored with the only version
    /// </summary>
    private long JournalPosition()
    {
        using var con = new SqliteConnection($"Data Source={DBFILE};Pooling=False");
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = @"SELECT ""NextUsn"" FROM ""ChangeJournalData""";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    [Test]
    [Category("USN")]
    public async Task AFailedFileThatIsDeletedIsNotKept()
    {
        var other = Path.Combine(DATAFOLDER, "other.txt");
        var locked = Path.Combine(DATAFOLDER, "locked.txt");
        File.WriteAllText(other, "1");
        File.WriteAllText(locked, "locked");
        TestUtils.AssertResults(await BackupAsync());

        File.WriteAllText(other, "22");
        File.WriteAllText(locked, "changed");
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.That((await BackupAsync()).Warnings, Is.Not.Empty);

        File.Delete(locked);
        File.WriteAllText(other, "333");
        TestUtils.AssertResults(await BackupAsync());
        Assert.That(await FilesInNewestVersionAsync(), Has.No.Member(locked).And.Member(other));
    }
}
