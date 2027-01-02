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
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests for the comparison of a version with the current content of the source
/// </summary>
public class CompareSourceTests : BasicSetupHelper
{
    private static readonly DateTime FileTime = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private string PathOf(params string[] parts) => Path.Combine([DATAFOLDER, .. parts]);

    private void Write(string name, string content, DateTime? time = null)
    {
        var path = PathOf(name.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, time ?? FileTime);
    }

    private Dictionary<string, string?> Options(params (string Key, string Value)[] extra)
    {
        var options = new Dictionary<string, string?>(TestOptions);
        foreach (var (key, value) in extra)
            options[key] = value;
        return options;
    }

    private async Task BackupAsync(IFilter? filter = null, params string[] sources)
    {
        using var c = new Controller("file://" + TARGETFOLDER, Options(), null);
        TestUtils.AssertResults(await c.BackupAsync(sources.Length == 0 ? [DATAFOLDER] : sources, filter));
    }

    private async Task<IListChangesResults> CompareAsync(Dictionary<string, string?>? options = null, IFilter? filter = null, params string[] sources)
    {
        using var c = new Controller("file://" + TARGETFOLDER, options ?? Options(), null);
        return await c.CompareSourceAsync(sources.Length == 0 ? [DATAFOLDER] : sources, filter, null);
    }

    /// <summary>
    /// Lists the changes as "+name", "-name" and "~name", relative to the data folder
    /// </summary>
    private string[] Changes(IListChangesResults result)
        => (result.ChangeDetails ?? [])
            .Select(x => (x.Item1 switch { ListChangesChangeType.Added => "+", ListChangesChangeType.Deleted => "-", _ => "~" })
                + Path.GetRelativePath(DATAFOLDER, x.Item3).Replace('\\', '/').TrimEnd('/'))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

    [SetUp]
    public void WriteSource()
    {
        Write("same.txt", "same");
        Write("edited.txt", "before");
        Write("grown.txt", "short");
        Write("touched.txt", "touched");
        Write("gone.txt", "gone");
        Write("folder/kept.txt", "kept");
        Write("removed/a.txt", "a");
    }

    [Test]
    [Category("Targeted")]
    public async Task AnUnchangedSourceHasNoChanges()
    {
        await BackupAsync();
        var result = await CompareAsync();
        TestUtils.AssertResults(result);
        Assert.That(Changes(result), Is.Empty);
        Assert.That(result.CurrentSize, Is.EqualTo(result.PreviousSize));
        Assert.That(result.BaseVersionIndex, Is.EqualTo(0));
        Assert.That(result.CompareVersionIndex, Is.EqualTo(-1), "The source is not a version");
    }

    [Test]
    [Category("Targeted")]
    public async Task ChangesInTheSourceAreFound()
    {
        await BackupAsync();

        Write("edited.txt", "afters", FileTime.AddDays(1));
        Write("grown.txt", "much longer");
        Write("touched.txt", "touched", FileTime.AddDays(1));
        Write("added/new.txt", "new");
        File.Delete(PathOf("gone.txt"));
        Directory.Delete(PathOf("removed"), true);

        var result = await CompareAsync();
        TestUtils.AssertResults(result);
        Assert.That(Changes(result), Is.EqualTo(new[] { "+added", "+added/new.txt", "-gone.txt", "-removed", "-removed/a.txt", "~edited.txt", "~grown.txt" }),
            "A file with a new time but the same content is not changed");
        Assert.That((result.AddedFolders, result.AddedFiles, result.DeletedFolders, result.DeletedFiles, result.ModifiedFolders, result.ModifiedFiles), Is.EqualTo((1L, 1L, 1L, 2L, 0L, 2L)));

        // The backup is not changed by it
        Assert.That(Changes(await CompareAsync()), Is.EqualTo(Changes(result)));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheContentIsReadWhenTheTimeIsNotTrusted()
    {
        await BackupAsync();
        Write("edited.txt", "BEFORE");

        Assert.That(Changes(await CompareAsync()), Is.Empty, "The size and time are the same");
        Assert.That(Changes(await CompareAsync(Options(("disable-filetime-check", "true")))), Is.EqualTo(new[] { "~edited.txt" }));
    }

    [Test]
    [Category("Targeted")]
    public async Task AnOlderVersionCanBeCompared()
    {
        await BackupAsync();
        await Task.Delay(1100);
        Write("second.txt", "second");
        await BackupAsync();

        Assert.That(Changes(await CompareAsync()), Is.Empty);
        var result = await CompareAsync(Options(("version", "1")));
        Assert.That(Changes(result), Is.EqualTo(new[] { "+second.txt" }));
        Assert.That(result.BaseVersionIndex, Is.EqualTo(1));
    }

    [Test]
    [Category("Targeted")]
    public async Task OnlyTheGivenSourcesAreCompared()
    {
        await BackupAsync();
        File.Delete(PathOf("gone.txt"));
        File.Delete(PathOf("folder", "kept.txt"));

        Assert.That(Changes(await CompareAsync(null, null, PathOf("folder"))), Is.EqualTo(new[] { "-folder/kept.txt" }));
    }

    [Test]
    [Category("Targeted")]
    public async Task ASourceThatNoLongerExistsIsDeleted()
    {
        await BackupAsync(null, PathOf("folder"), PathOf("removed"));
        Directory.Delete(PathOf("removed"), true);

        var result = await CompareAsync(Options(("allow-missing-source", "true")), null, PathOf("folder"), PathOf("removed"));
        Assert.That(Changes(result), Is.EqualTo(new[] { "-removed", "-removed/a.txt" }));
    }

    [Test]
    [Category("Targeted")]
    public async Task AllIsDeletedWhenNoSourceExists([Values] bool allowMissing)
    {
        await BackupAsync(null, PathOf("folder"), PathOf("removed"));
        Directory.Delete(PathOf("folder"), true);
        Directory.Delete(PathOf("removed"), true);

        var options = allowMissing ? Options(("allow-missing-source", "true")) : Options();
        var result = await CompareAsync(options, null, PathOf("folder"), PathOf("removed"));
        Assert.That(Changes(result), Is.EqualTo(new[] { "-folder", "-folder/kept.txt", "-removed", "-removed/a.txt" }));
        Assert.That(result.CurrentSize, Is.EqualTo(0));
        Assert.That(result.Errors, Is.Empty);
        Assert.That(result.Warnings.Any(), Is.EqualTo(!allowMissing), "The missing sources are still pointed out");
    }

    [Test]
    [Category("Targeted")]
    public async Task ExcludedFilesAreNotReported()
    {
        await BackupAsync();
        Write("new.log", "log");
        File.Delete(PathOf("gone.txt"));

        var exclude = new FilterExpression(new[] { "*.log", "*gone.txt" }, false);
        Assert.That(Changes(await CompareAsync(null, exclude)), Is.Empty);

        // With only includes, the enumeration keeps folders that the filter does not name
        var include = new FilterExpression("*.txt", true);
        Assert.That(Changes(await CompareAsync(null, include)), Is.EqualTo(new[] { "-gone.txt" }));
    }

    [Test]
    [Category("Targeted")]
    public async Task FilesTheBackupWouldSkipAreNotReported()
    {
        await BackupAsync();
        Write("large.bin", new string('x', 5000));
        Write("same.txt", new string('x', 5000));

        Assert.That(Changes(await CompareAsync(Options(("skip-files-larger-than", "2kb")))), Is.Empty);
        Assert.That(Changes(await CompareAsync()), Is.EqualTo(new[] { "+large.bin", "~same.txt" }));
    }

    [Test]
    [Category("Targeted")]
    public async Task SymlinksAreCompared()
    {
        if (OperatingSystem.IsWindows())
            Assert.Ignore("Creating symbolic links needs extra rights on Windows");

        File.CreateSymbolicLink(PathOf("link"), "same.txt");
        File.CreateSymbolicLink(PathOf("replaced"), "same.txt");
        await BackupAsync();
        Assert.That(Changes(await CompareAsync()), Is.Empty);

        File.Delete(PathOf("link"));
        File.CreateSymbolicLink(PathOf("link"), "edited.txt");
        File.Delete(PathOf("replaced"));
        Write("replaced", "now a file");

        var result = await CompareAsync();
        Assert.That(Changes(result), Is.EqualTo(new[] { "~link", "~replaced" }));
        Assert.That((result.ModifiedSymlinks, result.ModifiedFiles), Is.EqualTo((1L, 1L)));
    }

    [Test]
    [Category("Targeted")]
    public async Task UnreadableFilesAndFoldersAreNotDeleted()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("The test uses Unix permissions");
            return;
        }

        if (Environment.IsPrivilegedProcess)
            Assert.Ignore("The files can still be read");

        await BackupAsync();
        File.SetLastWriteTimeUtc(PathOf("edited.txt"), FileTime.AddDays(1));
        File.SetUnixFileMode(PathOf("edited.txt"), UnixFileMode.None);
        File.SetUnixFileMode(PathOf("folder"), UnixFileMode.None);
        try
        {
            var result = await CompareAsync();
            Assert.That(Changes(result), Is.Empty);
            Assert.That(result.Warnings, Is.Not.Empty);
        }
        finally
        {
            File.SetUnixFileMode(PathOf("folder"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(PathOf("edited.txt"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Test]
    [Category("Targeted")]
    public void TheLocalDatabaseIsNeeded()
    {
        var ex = Assert.ThrowsAsync<UserInformationException>(() => CompareAsync());
        Assert.That(ex!.HelpID, Is.EqualTo("CompareSourceNeedsDatabase"));
    }

    [Test]
    [Category("Targeted")]
    public async Task TheCommandLineListsTheChanges()
    {
        await BackupAsync();
        Write("added.txt", "new");
        File.Delete(PathOf("gone.txt"));

        using var output = new StringWriter();
        using var error = new StringWriter();
        var args = new[] { "compare-source", "file://" + TARGETFOLDER, DATAFOLDER, "--dbpath=" + DBFILE };
        var exit = Duplicati.CommandLine.Program.RunCommandLine(output, error, _ => { }, args);

        Assert.That(exit, Is.EqualTo(0), output + Environment.NewLine + error);
        Assert.That(output.ToString(), Does.Contain("  + " + PathOf("added.txt")));
        Assert.That(output.ToString(), Does.Contain("  - " + PathOf("gone.txt")));
        Assert.That(output.ToString(), Does.Contain("Size of source: "));

        // The source has no version number. Only these lines are checked, as the paths
        // and the dates, which are written for the current culture, can hold "-1" as well
        Assert.That(output.ToString(), Does.Contain(Environment.NewLine + "  source: "));
        Assert.That(output.ToString(), Does.Not.Contain("  -1: "));
        Assert.That(output.ToString(), Does.Not.Contain("backup -1"));
    }
}
