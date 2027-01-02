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
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A file with the same timestamp and size as in the previous backup is taken as unchanged
/// without reading its metadata, unless the metadata is asked for.
/// </summary>
public class UnchangedFileScanTests : BasicSetupHelper
{
    private async Task<IBackupResults> BackupAsync(Dictionary<string, string?> options)
    {
        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.BackupAsync([DATAFOLDER]);
        Assert.That(results.Errors, Is.Empty, string.Join("\n", results.Errors));
        Assert.That(results.Warnings, Is.Empty, string.Join("\n", results.Warnings));
        return results;
    }

    /// <summary>
    /// Changes the permissions of the file, which leaves its timestamp and size as they were.
    /// </summary>
    private static void ChangePermissions(string path)
    {
        // The tests that change permissions are left out on Windows
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();

        var modified = File.GetLastWriteTimeUtc(path);
        File.SetUnixFileMode(path, File.GetUnixFileMode(path) ^ UnixFileMode.OtherRead);
        Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(modified));
    }

    [Test]
    [Category("Border")]
    [Platform(Exclude = "Win")]
    public async Task UnchangedFileIsNotOpenedWhenOnlyItsPermissionsChangeAsync()
    {
        var path = Path.Combine(DATAFOLDER, "file.txt");
        File.WriteAllText(path, "some data");
        var options = TestOptions.Expand(new { no_encryption = true });

        await BackupAsync(options);
        ChangePermissions(path);
        var results = await BackupAsync(options);

        Assert.That(results.OpenedFiles, Is.EqualTo(0));
        Assert.That(results.ModifiedFiles, Is.EqualTo(0));
    }

    [Test]
    [Category("Border")]
    [Platform(Exclude = "Win")]
    public async Task ChangedPermissionsAreStoredWhenMetadataIsAlwaysCheckedAsync()
    {
        var path = Path.Combine(DATAFOLDER, "file.txt");
        File.WriteAllText(path, "some data");
        var options = TestOptions.Expand(new { no_encryption = true, always_check_metadata = true });

        await BackupAsync(options);
        ChangePermissions(path);
        var results = await BackupAsync(options);

        Assert.That(results.OpenedFiles, Is.EqualTo(1));
        Assert.That(results.ModifiedFiles, Is.EqualTo(1));
    }

    [Test]
    [Category("Border")]
    public async Task ChangedFileWithTheSameSizeIsStoredAsync()
    {
        var path = Path.Combine(DATAFOLDER, "file.txt");
        File.WriteAllText(path, "some data");
        var options = TestOptions.Expand(new { no_encryption = true });

        await BackupAsync(options);
        File.WriteAllText(path, "more data");
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(5));
        var results = await BackupAsync(options);

        Assert.That(results.OpenedFiles, Is.EqualTo(1));
        Assert.That(results.ModifiedFiles, Is.EqualTo(1));
    }

    [Test]
    [Category("Border")]
    public async Task ChangedSizeWithTheSameTimestampIsStoredAsync()
    {
        var path = Path.Combine(DATAFOLDER, "file.txt");
        File.WriteAllText(path, "some data");
        var modified = File.GetLastWriteTimeUtc(path);
        var options = TestOptions.Expand(new { no_encryption = true });

        await BackupAsync(options);
        File.WriteAllText(path, "some data, and more");
        File.SetLastWriteTimeUtc(path, modified);
        var results = await BackupAsync(options);

        Assert.That(results.OpenedFiles, Is.EqualTo(1));
        Assert.That(results.ModifiedFiles, Is.EqualTo(1));
    }

    /// <summary>
    /// The file list of a backup is put in a table many entries at a time when it is verified;
    /// the number of files here fills some batches and leaves a rest.
    /// </summary>
    [Test]
    [Category("Border")]
    public async Task FileListWithManyEntriesVerifiesAsync()
    {
        for (var i = 0; i < 257; i++)
            File.WriteAllText(Path.Combine(DATAFOLDER, $"file-{i:000}.txt"), $"data {i}");
        var options = TestOptions.Expand(new { no_encryption = true });

        await BackupAsync(options);

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.TestAsync(100);
        Assert.That(results.Errors, Is.Empty, string.Join("\n", results.Errors));
        Assert.That(results.Verifications.Count(x => x.Key.Contains(".dlist.")), Is.EqualTo(1));
        Assert.That(results.Verifications.SelectMany(x => x.Value).Select(x => $"{x.Key}: {x.Value}"), Is.Empty);
    }

    /// <summary>
    /// A file list that differs from the database is still reported after the entries are put in the table in batches.
    /// </summary>
    [Test]
    [Category("Border")]
    public async Task FileListThatDiffersFromTheDatabaseIsReportedAsync()
    {
        for (var i = 0; i < 257; i++)
            File.WriteAllText(Path.Combine(DATAFOLDER, $"file-{i:000}.txt"), $"data {i}");
        var options = TestOptions.Expand(new { no_encryption = true });

        await BackupAsync(options);

        using (var con = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DBFILE};Pooling=false"))
        {
            con.Open();
            using var cmd = con.CreateCommand();
            cmd.CommandText = @"DELETE FROM ""FilesetEntry"" WHERE ""FileID"" IN (SELECT ""ID"" FROM ""FileLookup"" WHERE ""Path"" IN ('file-003.txt', 'file-250.txt'))";
            Assert.That(cmd.ExecuteNonQuery(), Is.EqualTo(2));
        }

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.TestAsync(100);
        var extra = results.Verifications.SelectMany(x => x.Value).Where(x => x.Key == TestEntryStatus.Extra).Select(x => Path.GetFileName(x.Value)).OrderBy(x => x).ToList();
        Assert.That(extra, Is.EqualTo(new[] { "file-003.txt", "file-250.txt" }));
    }
}
