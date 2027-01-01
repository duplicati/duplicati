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
using System.IO.Compression;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A version records how many source paths the backup could not read, so a restore can tell
/// that the version is not complete also when the machine and its logs are gone (issue #2346)
/// </summary>
public class FilesetPathCountsTests : BasicSetupHelper
{
    private Dictionary<string, string?> Options => TestOptions.Expand(new { no_encryption = true });

    private string Target => "file://" + TARGETFOLDER;

    private string[] DlistFiles
        => Directory.GetFiles(TARGETFOLDER, "*.dlist.*", SearchOption.TopDirectoryOnly)
            .OrderBy(x => Path.GetFileName(x), StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// Makes a file impossible to read until disposed: locked on Windows, without permissions elsewhere
    /// </summary>
    private static IDisposable Unreadable(string path)
    {
        if (OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.None);
        return new Restore(() =>
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, mode);
        });
    }

    /// <summary>
    /// Makes a folder impossible to list until disposed, while the folder itself can still be read
    /// </summary>
    private static IDisposable Unlistable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(path);
            var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
            var security = info.GetAccessControl();
            security.AddAccessRule(rule);
            info.SetAccessControl(security);
            return new Restore(() =>
            {
                if (!OperatingSystem.IsWindows())
                    return;
                var s = info.GetAccessControl();
                s.RemoveAccessRule(rule);
                info.SetAccessControl(s);
            });
        }

        var mode = File.GetUnixFileMode(path);
        File.SetUnixFileMode(path, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new Restore(() =>
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, mode);
        });
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    private async Task<(long Version, long? Skipped, long? Incomplete)[]> GetCountsAsync()
    {
        using var c = new Library.Main.Controller(Target, Options, null);
        var result = await c.ListFilesetsAsync();
        return result.Filesets
            .OrderBy(x => x.Version)
            .Select(x => (x.Version, x.SkippedPaths, x.IncompletePaths))
            .ToArray();
    }

    private static JObject ReadFilesetData(string dlist)
    {
        using var zip = ZipFile.OpenRead(dlist);
        using var reader = new StreamReader(zip.GetEntry("fileset")!.Open());
        return JObject.Parse(reader.ReadToEnd());
    }

    private static void ChangeFilesetData(string dlist, Action<JObject> change)
    {
        var data = ReadFilesetData(dlist);
        change(data);

        using var zip = ZipFile.Open(dlist, ZipArchiveMode.Update);
        zip.GetEntry("fileset")!.Delete();
        using var writer = new StreamWriter(zip.CreateEntry("fileset").Open());
        writer.Write(data.ToString(Newtonsoft.Json.Formatting.None));
    }

    /// <summary>
    /// Gets what the command line prints after the time of each version, newest first
    /// </summary>
    private string[] VersionsInOutput(string command, params string[] extra)
    {
        using var output = new StringWriter();
        var args = new[] { command, Target }
            .Concat(Options.Select(x => $"--{x.Key}={x.Value}"))
            .Concat(extra)
            .ToArray();
        Assert.That(Duplicati.CommandLine.Program.RunCommandLine(output, output, _ => { }, args), Is.EqualTo(0), output.ToString());

        return output.ToString()
            .Split('\n')
            .Select(x => System.Text.RegularExpressions.Regex.Match(x.TrimEnd(), @"^\d+\t: [^,(]*(?<rest>.*)$"))
            .Where(x => x.Success)
            .Select(x => x.Groups["rest"].Value)
            .ToArray();
    }

    private static (long? Skipped, long? Incomplete) CountsIn(string dlist)
    {
        var data = ReadFilesetData(dlist);
        return ((long?)data["SkippedPaths"], (long?)data["IncompletePaths"]);
    }

    /// <summary>
    /// The reason a file that cannot be read is recorded with
    /// </summary>
    private static string UnreadableReason => OperatingSystem.IsWindows() ? "FileLocked" : "PermissionDenied";

    private static (string Path, string Reason, bool InFileset)[] FailedPathsIn(string dlist)
    {
        using var zip = ZipFile.OpenRead(dlist);
        var entry = zip.GetEntry("failed-paths.json");
        if (entry == null)
            return [];
        using var reader = new StreamReader(entry.Open());
        return JArray.Parse(reader.ReadToEnd())
            .Select(x => ((string)x["Path"]!, (string)x["Reason"]!, (bool)x["InFileset"]!))
            .ToArray();
    }

    /// <summary>
    /// The failed paths the local database has, by the time of their fileset, oldest first
    /// </summary>
    private (string Path, string Reason, bool InFileset)[][] FailedPathsInDatabase()
    {
        using var con = new SqliteConnection($"Data Source={DBFILE};Pooling=False");
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = @"
            SELECT ""f"".""ID"", ""p"".""Path"", ""p"".""Reason"", ""p"".""InFileset""
            FROM ""Fileset"" ""f""
            LEFT JOIN ""FilesetFailedPath"" ""p"" ON ""p"".""FilesetID"" = ""f"".""ID""
            ORDER BY ""f"".""Timestamp"", ""p"".""Path""";
        var rows = new List<(long, string?, string?, long?)>();
        using (var rd = cmd.ExecuteReader())
            while (rd.Read())
                rows.Add((rd.GetInt64(0), rd.IsDBNull(1) ? null : rd.GetString(1), rd.IsDBNull(2) ? null : rd.GetString(2), rd.IsDBNull(3) ? null : rd.GetInt64(3)));
        return rows
            .GroupBy(x => x.Item1)
            .Select(g => g.Where(x => x.Item2 != null).Select(x => (x.Item2!, x.Item3!, x.Item4 != 0)).ToArray())
            .ToArray();
    }

    /// <summary>
    /// Changes the files inside a dlist file
    /// </summary>
    private static void ChangeDlist(string dlist, Action<Dictionary<string, byte[]>> change)
    {
        var entries = new Dictionary<string, byte[]>();
        using (var zip = ZipFile.OpenRead(dlist))
            foreach (var entry in zip.Entries)
            {
                using var s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                entries[entry.FullName] = ms.ToArray();
            }

        change(entries);
        File.Delete(dlist);
        using (var zip = ZipFile.Open(dlist, ZipArchiveMode.Create))
            foreach (var (name, bytes) in entries)
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(bytes);
            }
    }

    /// <summary>
    /// Runs a query on the local database that returns a number
    /// </summary>
    private long QueryDatabase(string sql)
    {
        using var con = new SqliteConnection($"Data Source={DBFILE};Pooling=False");
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>
    /// Backs up a folder with two files, then again with one of them changed and impossible to read
    /// </summary>
    private async Task BackupWithASkippedFileAsync()
    {
        var file = Path.Combine(DATAFOLDER, "mail.pst");
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");
        File.WriteAllText(file, "mail");
        using (var c = new Library.Main.Controller(Target, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        File.WriteAllText(file, "more mail");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(1));
        using (Unreadable(file))
        using (var c = new Library.Main.Controller(Target, Options, null))
        {
            var result = await c.BackupAsync([DATAFOLDER]);
            Assert.That(result.Errors, Is.Empty);
            Assert.That(result.Warnings, Is.Not.Empty, "Reading the file should fail");
        }
    }

    private async Task<(bool Recorded, (string Path, string Reason, bool InVersion)[] Paths)> ListFailedPathsAsync(long version)
    {
        var options = new Dictionary<string, string?>(Options) { ["version"] = version.ToString() };
        using var c = new Library.Main.Controller(Target, options, null);
        var result = await c.ListFailedPathsAsync();
        Assert.That(result.BackupVersion, Is.EqualTo(version));
        return (result.Recorded, result.Paths.Select(x => (x.Path, x.Reason, x.InVersion)).ToArray());
    }

    private async Task RecreateDatabaseAsync()
    {
        File.Delete(DBFILE);
        using var c = new Library.Main.Controller(Target, Options, null);
        TestUtils.AssertResults(await c.RepairAsync());
    }

    [Test]
    [Category("Targeted")]
    public async Task TheVersionRecordsASkippedFileAsync()
    {
        await BackupWithASkippedFileAsync();

        var expected = new (long, long?, long?)[] { (0, 1, 0), (1, 0, 0) };
        var skipped = new[] { (Path.Combine(DATAFOLDER, "mail.pst"), UnreadableReason, false) };
        Assert.That(await GetCountsAsync(), Is.EqualTo(expected));
        Assert.That(DlistFiles.Select(CountsIn), Is.EqualTo(new (long?, long?)[] { (0, 0), (1, 0) }), "The dlist files carry the counts");
        Assert.That(FailedPathsIn(DlistFiles.First()), Is.Empty, "The first backup failed on nothing");
        Assert.That(FailedPathsIn(DlistFiles.Last()), Is.EqualTo(skipped), "The dlist file names the skipped file");
        Assert.That(FailedPathsInDatabase(), Is.EqualTo(new[] { Array.Empty<(string, string, bool)>(), skipped }));

        // Without the local database, the counts and paths come back from the dlist files
        await RecreateDatabaseAsync();
        Assert.That(await GetCountsAsync(), Is.EqualTo(expected));
        Assert.That(FailedPathsInDatabase(), Is.EqualTo(new[] { Array.Empty<(string, string, bool)>(), skipped }));
    }

    [Test]
    [Category("Targeted")]
    public async Task ListFailedPathsNamesTheSkippedFileAsync()
    {
        await BackupWithASkippedFileAsync();

        // Read from a recreated database, as after losing the machine
        await RecreateDatabaseAsync();
        Assert.That(await ListFailedPathsAsync(0), Is.EqualTo((true, new[] { (Path.Combine(DATAFOLDER, "mail.pst"), UnreadableReason, false) })));
        Assert.That(await ListFailedPathsAsync(1), Is.EqualTo((true, Array.Empty<(string, string, bool)>())));

        using var c = new Library.Main.Controller(Target, new Dictionary<string, string?>(Options) { ["version"] = "2" }, null);
        Assert.ThrowsAsync<Library.Interface.UserInformationException>(() => c.ListFailedPathsAsync());
    }

    [Test]
    [Category("Targeted")]
    public void ListFailedPathsResultsSurviveTheControllerProcess()
    {
        var dto = new Library.Main.IPC.Dto.ListFailedPathsResultsDto
        {
            BackupVersion = 3,
            Time = new DateTime(2026, 12, 20, 1, 2, 3, DateTimeKind.Utc),
            Recorded = true,
            Paths = [new() { Path = "/a/b.pst", Reason = "FileLocked", InVersion = false }, new() { Path = "/a/", Reason = "PathProcessingErrorEnumerate", InVersion = true }],
        };
        var json = System.Text.Json.JsonSerializer.Serialize<Library.Interface.IListFailedPathsResults>(new Library.Main.IPC.ListFailedPathsResultsWrapper(dto), Library.Main.IPC.RpcJsonOptions.Options);
        var read = System.Text.Json.JsonSerializer.Deserialize<Library.Interface.IListFailedPathsResults>(json, Library.Main.IPC.RpcJsonOptions.Options)!;

        Assert.That(read.BackupVersion, Is.EqualTo(3));
        Assert.That(read.Time, Is.EqualTo(dto.Time));
        Assert.That(read.Recorded, Is.True);
        Assert.That(read.Paths.Select(x => (x.Path, x.Reason, x.InVersion)), Is.EqualTo(new[] { ("/a/b.pst", "FileLocked", false), ("/a/", "PathProcessingErrorEnumerate", true) }));
    }

    [Test]
    [Category("Targeted")]
    public async Task APathThatIsKeptWithAProblemIsCountedAsIncompleteAsync()
    {
        var folder = Path.Combine(DATAFOLDER, "folder");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "inside.txt"), "inside");
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");

        // The folder is in the version, but what is in it could not be listed
        using (Unlistable(folder))
        using (var c = new Library.Main.Controller(Target, Options, null))
        {
            var result = await c.BackupAsync([DATAFOLDER]);
            Assert.That(result.Errors, Is.Empty);
            Assert.That(result.Warnings, Is.Not.Empty, "Listing the folder should fail");
        }

        Assert.That(await GetCountsAsync(), Is.EqualTo(new (long, long?, long?)[] { (0, 0, 1) }));
        var failed = FailedPathsInDatabase().Single();
        Assert.That(failed.Select(x => (x.Path.TrimEnd(Path.DirectorySeparatorChar), x.InFileset)), Is.EqualTo(new[] { (folder, true) }));
    }

    [Test]
    [Category("Targeted")]
    public async Task PurgeKeepsTheCountsAsync()
    {
        await BackupWithASkippedFileAsync();

        using (var c = new Library.Main.Controller(Target, Options, null))
            TestUtils.AssertResults(await c.PurgeFilesAsync(null, new Library.Utility.FilterExpression(Path.Combine(DATAFOLDER, "a.txt"))));

        var expected = new (long, long?, long?)[] { (0, 1, 0), (1, 0, 0) };
        var skipped = new[] { (Path.Combine(DATAFOLDER, "mail.pst"), UnreadableReason, false) };
        Assert.That(await GetCountsAsync(), Is.EqualTo(expected));
        Assert.That(FailedPathsInDatabase(), Is.EqualTo(new[] { Array.Empty<(string, string, bool)>(), skipped }), "The replacing fileset has the paths, and the replaced one is gone");
        Assert.That(FailedPathsIn(DlistFiles.Last()), Is.EqualTo(skipped));

        await RecreateDatabaseAsync();
        Assert.That(await GetCountsAsync(), Is.EqualTo(expected));
        Assert.That(FailedPathsInDatabase(), Is.EqualTo(new[] { Array.Empty<(string, string, bool)>(), skipped }));
    }

    [Test]
    [Category("Targeted")]
    public async Task ARepairedDlistFileKeepsTheCountsAsync()
    {
        await BackupWithASkippedFileAsync();

        var newest = DlistFiles.Last();
        File.Delete(newest);
        using (var c = new Library.Main.Controller(Target, Options, null))
            TestUtils.AssertResults(await c.RepairAsync());

        Assert.That(File.Exists(newest), Is.True, "Repair writes the dlist file again");
        Assert.That(CountsIn(newest), Is.EqualTo(((long?)1, (long?)0)));
        Assert.That(FailedPathsIn(newest), Is.EqualTo(new[] { (Path.Combine(DATAFOLDER, "mail.pst"), UnreadableReason, false) }));
    }

    [TestCase(false)]
    [TestCase(true)]
    [Category("Targeted")]
    public async Task ARecreateDoesNotGiveThePathsOfAnUnreadableVersionToAnotherAsync(bool newestIsUnreadable)
    {
        // Two versions that each failed on a file of their own
        var files = new[] { "first.txt", "second.txt" }.Select(x => Path.Combine(DATAFOLDER, x)).ToArray();
        foreach (var file in files)
        {
            File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), file);
            File.WriteAllText(file, file);
            using (Unreadable(file))
            using (var c = new Library.Main.Controller(Target, Options, null))
                Assert.That((await c.BackupAsync([DATAFOLDER])).Errors, Is.Empty);
        }

        ChangeDlist(newestIsUnreadable ? DlistFiles.Last() : DlistFiles.First(), entries => entries["filelist.json"] = entries["filelist.json"][..^20]);
        File.Delete(DBFILE);
        // The unittest mode stops at the first problem
        using (var c = new Library.Main.Controller(Target, new Dictionary<string, string?>(Options) { ["unittest-mode"] = "false" }, null))
            Assert.That((await c.RepairAsync()).Warnings.Any(x => x.Contains("FileProcessingFailed")), Is.True, "Reading the dlist file should fail");

        Assert.That(FailedPathsInDatabase(), Is.EqualTo(new[] { new[] { (files[newestIsUnreadable ? 0 : 1], UnreadableReason, false) } }));
    }

    [Test]
    [Category("Targeted")]
    public async Task RepairingABrokenFilesetKeepsEachPathOnceAsync()
    {
        await BackupWithASkippedFileAsync();

        // A fileset with an entry for a file that is not in the database is read again from its dlist file
        Assert.That(QueryDatabase(@"DELETE FROM ""FileLookup"" WHERE ""Path"" = 'a.txt'; SELECT changes()"), Is.EqualTo(1));
        using (var c = new Library.Main.Controller(Target, Options, null))
            Assert.That((await c.RepairAsync()).Messages.Any(x => x.Contains("RepairingBrokenFileset]")), Is.True, "The fileset should be repaired");

        Assert.That(FailedPathsInDatabase(), Is.EqualTo(new[] { Array.Empty<(string, string, bool)>(), [(Path.Combine(DATAFOLDER, "mail.pst"), UnreadableReason, false)] }));
    }

    [Test]
    [Category("Targeted")]
    public async Task AFilesetThatIsRemovedAsItBecameEmptyLeavesNoPathsAsync()
    {
        await BackupWithASkippedFileAsync();
        Assert.That(QueryDatabase(@"SELECT COUNT(*) FROM ""FilesetFailedPath"""), Is.EqualTo(1));

        // Without the metadata in the dblock files, nothing is left of the filesets
        await using (var db = await Library.Main.Database.Local.LocalDatabase.CreateLocalDatabaseAsync(DBFILE, "test", true, null, CancellationToken.None))
        {
            await db.RemoveRemoteVolumesAsync(Directory.GetFiles(TARGETFOLDER, "*.dblock.*").Select(x => Path.GetFileName(x)), CancellationToken.None);
            await db.Transaction.CommitAsync(CancellationToken.None);
        }

        Assert.That(QueryDatabase(@"SELECT COUNT(*) FROM ""Fileset"""), Is.Zero);
        Assert.That(QueryDatabase(@"SELECT COUNT(*) FROM ""FilesetFailedPath"""), Is.Zero);
    }

    [Test]
    [Category("Targeted")]
    public async Task ADamagedPathEntryIsIgnoredAsync()
    {
        await BackupWithASkippedFileAsync();
        ChangeDlist(DlistFiles.Last(), entries => entries["failed-paths.json"] = System.Text.Encoding.UTF8.GetBytes(
            @"[{""Path"":""/no-reason""},{""Reason"":""FileLocked""},null,{""Path"":""/a"",""Reason"":""FileLocked"",""InFileset"":true}]"));

        await RecreateDatabaseAsync();
        Assert.That(FailedPathsInDatabase(), Is.EqualTo(new[] { Array.Empty<(string, string, bool)>(), [("/a", "FileLocked", true)] }));
    }

    [Test]
    [Category("Targeted")]
    public async Task AVersionWithOnlyTheCountsDoesNotRecordThePathsAsync()
    {
        await BackupWithASkippedFileAsync();
        ChangeDlist(DlistFiles.Last(), entries => Assert.That(entries.Remove("failed-paths.json"), Is.True));

        await RecreateDatabaseAsync();
        Assert.That(await GetCountsAsync(), Is.EqualTo(new (long, long?, long?)[] { (0, 1, 0), (1, 0, 0) }));
        Assert.That(await ListFailedPathsAsync(0), Is.EqualTo((false, Array.Empty<(string, string, bool)>())));
        Assert.That(await ListFailedPathsAsync(1), Is.EqualTo((true, Array.Empty<(string, string, bool)>())));
    }

    [Test]
    [Category("Targeted")]
    public async Task AVersionFromAnOlderReleaseHasNoCountsAsync()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");
        using (var c = new Library.Main.Controller(Target, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // Remove the counts from the dlist file, as an older release writes it
        ChangeFilesetData(DlistFiles.Single(), data =>
        {
            data.Remove("SkippedPaths");
            data.Remove("IncompletePaths");
        });

        await RecreateDatabaseAsync();
        Assert.That(await GetCountsAsync(), Is.EqualTo(new (long, long?, long?)[] { (0, null, null) }));
        Assert.That(await ListFailedPathsAsync(0), Is.EqualTo((false, Array.Empty<(string, string, bool)>())));
    }

    /// <summary>
    /// The list command shows which versions may not have everything from the source,
    /// from the local database, without counting the files, and from the dlist files
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task TheListCommandShowsTheProblemsOfAVersionAsync()
    {
        await BackupWithASkippedFileAsync();

        // The oldest version looks like the one of a backup that was interrupted
        ChangeFilesetData(DlistFiles.First(), data => data["IsFullBackup"] = false);
        await RecreateDatabaseAsync();

        var fromDatabase = VersionsInOutput("list");
        Assert.That(fromDatabase, Has.Length.EqualTo(2));
        Assert.That(fromDatabase[0], Does.StartWith("(").And.EndsWith("), 1 skipped"));
        Assert.That(fromDatabase[1], Does.StartWith("(").And.EndsWith("), partial"));

        // The number of files is not compared, as list-filesets counts the folders as well
        var expected = new[] { ", 1 skipped", ", partial" };
        Assert.That(VersionsInOutput("list-filesets").Select(x => x[(x.IndexOf(')') + 1)..]), Is.EqualTo(expected), "Both commands show the same");
        Assert.That(VersionsInOutput("list", "--list-sets-only=true"), Is.EqualTo(expected));
        Assert.That(VersionsInOutput("list", "--no-local-db=true"), Is.EqualTo(expected));
    }

    /// <summary>
    /// A version without problems is shown as before
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task TheListCommandShowsNothingForACompleteVersionAsync()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");
        using (var c = new Library.Main.Controller(Target, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        Assert.That(VersionsInOutput("list"), Has.Length.EqualTo(1).And.All.EndsWith(")"));
        Assert.That(VersionsInOutput("list", "--list-sets-only=true"), Is.EqualTo(new[] { "" }));
        Assert.That(VersionsInOutput("list", "--no-local-db=true"), Is.EqualTo(new[] { "" }));
    }
}
