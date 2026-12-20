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
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A version records how many source paths the backup could not read, so a restore can tell
/// that the version is not complete also when the machine and its logs are gone (issue #2346)
/// </summary>
public class FilesetPathCountsTests : BasicSetupHelper
{
    private Dictionary<string, string> Options => TestOptions.Expand(new { no_encryption = true });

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

    private static (long? Skipped, long? Incomplete) CountsIn(string dlist)
    {
        var data = ReadFilesetData(dlist);
        return ((long?)data["SkippedPaths"], (long?)data["IncompletePaths"]);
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
        Assert.That(await GetCountsAsync(), Is.EqualTo(expected));
        Assert.That(DlistFiles.Select(CountsIn), Is.EqualTo(new (long?, long?)[] { (0, 0), (1, 0) }), "The dlist files carry the counts");

        // Without the local database, the counts come back from the dlist files
        await RecreateDatabaseAsync();
        Assert.That(await GetCountsAsync(), Is.EqualTo(expected));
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
    }

    [Test]
    [Category("Targeted")]
    public async Task PurgeKeepsTheCountsAsync()
    {
        await BackupWithASkippedFileAsync();

        using (var c = new Library.Main.Controller(Target, Options, null))
            TestUtils.AssertResults(await c.PurgeFilesAsync(null, new Library.Utility.FilterExpression(Path.Combine(DATAFOLDER, "a.txt"))));

        var expected = new (long, long?, long?)[] { (0, 1, 0), (1, 0, 0) };
        Assert.That(await GetCountsAsync(), Is.EqualTo(expected));

        await RecreateDatabaseAsync();
        Assert.That(await GetCountsAsync(), Is.EqualTo(expected));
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
    }

    [Test]
    [Category("Targeted")]
    public async Task AVersionFromAnOlderReleaseHasNoCountsAsync()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");
        using (var c = new Library.Main.Controller(Target, Options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        // Remove the counts from the dlist file, as an older release writes it
        var dlist = DlistFiles.Single();
        var entries = new Dictionary<string, byte[]>();
        using (var zip = ZipFile.OpenRead(dlist))
            foreach (var entry in zip.Entries)
            {
                using var s = entry.Open();
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                entries[entry.FullName] = ms.ToArray();
            }
        var data = ReadFilesetData(dlist);
        data.Remove("SkippedPaths");
        data.Remove("IncompletePaths");
        entries["fileset"] = System.Text.Encoding.UTF8.GetBytes(data.ToString(Newtonsoft.Json.Formatting.None));
        File.Delete(dlist);
        using (var zip = ZipFile.Open(dlist, ZipArchiveMode.Create))
            foreach (var (name, bytes) in entries)
            {
                using var s = zip.CreateEntry(name).Open();
                s.Write(bytes);
            }

        await RecreateDatabaseAsync();
        Assert.That(await GetCountsAsync(), Is.EqualTo(new (long, long?, long?)[] { (0, null, null) }));
    }
}
