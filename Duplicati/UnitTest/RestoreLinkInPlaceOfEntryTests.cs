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
using System.Text;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Snapshots;
using NUnit.Framework;
using Duplicati.Library.Common.IO;

namespace Duplicati.UnitTest;

/// <summary>
/// A restore to the original location writes where others may have write access. A folder or a
/// file that is swapped for a symbolic link after the backup must not send what is restored to
/// where the link points, as the restore often runs with more rights than whoever made the link.
/// </summary>
[TestFixture]
public class RestoreLinkInPlaceOfEntryTests : BasicSetupHelper
{
    /// <summary>The folder the links point to, which the restore has no business writing to</summary>
    private string Outside => Path.Combine(RESTOREFOLDER, "outside");

    /// <summary>
    /// Makes a symbolic link, or ignores the test where that is not possible
    /// </summary>
    private void CreateLinkOrIgnore(string link, string target, bool asDir)
    {
        try
        {
            systemIO.CreateSymlink(new PathString(link), new PathString(target), asDir);
        }
        catch (Exception e)
        {
            Assert.Ignore($"Client could not create a symbolic link. Error reported: {e.Message}");
        }
    }

    /// <summary>
    /// Backs up the data folder, which holds <c>docs/job.txt</c> and <c>note.txt</c>
    /// </summary>
    private async Task BackupAsync(string source)
    {
        Directory.CreateDirectory(Path.Combine(source, "docs"));
        File.WriteAllText(Path.Combine(source, "docs", "job.txt"), "from the backup");
        File.WriteAllText(Path.Combine(source, "note.txt"), "a note from the backup");

        using var c = new Controller("file://" + TARGETFOLDER, TestOptions, null);
        var results = await c.BackupAsync([source]);
        Assert.That(results.Errors, Is.Empty);
        Assert.That(results.Warnings, Is.Empty);
    }

    /// <summary>
    /// Restores to the original location, and returns the messages of what went wrong. The
    /// tests run in a mode where some failures end the restore and others are only reported.
    /// </summary>
    private async Task<List<string>> RestoreToOriginalLocationAsync(Dictionary<string, string?> options, string[]? paths)
    {
        try
        {
            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            var results = await c.RestoreAsync(paths);
            return results.Errors.Concat(results.Warnings).ToList();
        }
        catch (Exception ex)
        {
            return [ex.ToString()];
        }
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task FolderSwappedForLinkIsNotWrittenThrough([Values(true, false)] bool legacyRestore)
    {
        await BackupAsync(DATAFOLDER);

        var docs = Path.Combine(DATAFOLDER, "docs");
        Directory.Delete(docs, true);
        Directory.CreateDirectory(Outside);
        CreateLinkOrIgnore(docs, Outside, asDir: true);

        var problems = await RestoreToOriginalLocationAsync(new(TestOptions) { ["restore-legacy"] = legacyRestore.ToString() }, null);

        Assert.That(Directory.EnumerateFileSystemEntries(Outside), Is.Empty, "the restore wrote through the link");
        Assert.That(problems, Has.Some.Contains("is a symbolic link"), "the link was not reported");
        Assert.That(systemIO.IsSymlink(docs), Is.True, "the link was removed");
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task SelectedFileBelowFolderSwappedForLinkIsNotWritten([Values(true, false)] bool legacyRestore, [Values(true, false)] bool noLocalDb)
    {
        await BackupAsync(DATAFOLDER);

        var docs = Path.Combine(DATAFOLDER, "docs");
        Directory.Delete(docs, true);
        Directory.CreateDirectory(Outside);
        CreateLinkOrIgnore(docs, Outside, asDir: true);

        // Only the file is selected, so the folder that holds it is not among what is restored
        var problems = await RestoreToOriginalLocationAsync(
            new(TestOptions) { ["restore-legacy"] = legacyRestore.ToString(), ["no-local-db"] = noLocalDb.ToString() },
            [Path.Combine(docs, "job.txt")]);

        Assert.That(Directory.EnumerateFileSystemEntries(Outside), Is.Empty, "the restore wrote through the link");
        Assert.That(problems, Has.Some.Contains("is a symbolic link"), "the link was not reported");
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task FileSwappedForLinkIsNotOverwritten([Values(true, false)] bool legacyRestore)
    {
        await BackupAsync(DATAFOLDER);

        var note = Path.Combine(DATAFOLDER, "note.txt");
        var victim = Path.Combine(Outside, "victim.txt");
        Directory.CreateDirectory(Outside);
        File.WriteAllText(victim, "not from the backup");
        File.Delete(note);
        CreateLinkOrIgnore(note, victim, asDir: false);

        var problems = await RestoreToOriginalLocationAsync(
            new(TestOptions) { ["restore-legacy"] = legacyRestore.ToString(), ["overwrite"] = "true" }, null);

        Assert.That(File.ReadAllText(victim), Is.EqualTo("not from the backup"), "the restore wrote through the link");
        Assert.That(problems, Has.Some.Contains("is a symbolic link"), "the link was not reported");
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task LinkIsWrittenThroughWhenAllowed([Values(true, false)] bool legacyRestore)
    {
        await BackupAsync(DATAFOLDER);

        var docs = Path.Combine(DATAFOLDER, "docs");
        Directory.Delete(docs, true);
        Directory.CreateDirectory(Outside);
        CreateLinkOrIgnore(docs, Outside, asDir: true);

        var problems = await RestoreToOriginalLocationAsync(
            new(TestOptions) { ["restore-legacy"] = legacyRestore.ToString(), ["allow-restore-through-symlinks"] = "true" }, null);

        Assert.That(problems, Is.Empty);
        Assert.That(File.ReadAllText(Path.Combine(Outside, "job.txt")), Is.EqualTo("from the backup"));
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task LinkAboveTheSourceIsWrittenThrough([Values(true, false)] bool legacyRestore)
    {
        // The source is reached through a link that is not part of the backup, as a folder
        // below /var is on macOS
        var real = Path.Combine(RESTOREFOLDER, "real");
        var via = Path.Combine(RESTOREFOLDER, "via");
        Directory.CreateDirectory(real);
        CreateLinkOrIgnore(via, real, asDir: true);

        var source = Path.Combine(via, "data");
        await BackupAsync(source);
        File.Delete(Path.Combine(source, "docs", "job.txt"));

        var problems = await RestoreToOriginalLocationAsync(new(TestOptions) { ["restore-legacy"] = legacyRestore.ToString() }, null);

        Assert.That(problems, Is.Empty);
        Assert.That(File.ReadAllText(Path.Combine(real, "data", "docs", "job.txt")), Is.EqualTo("from the backup"));
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task LinkThatIsInTheBackupIsWrittenThrough([Values(true, false)] bool legacyRestore)
    {
        // The source is itself a link, so the backup holds the link and the files below it
        var real = Path.Combine(RESTOREFOLDER, "real");
        Directory.CreateDirectory(real);
        var source = Path.Combine(DATAFOLDER, "linked");
        CreateLinkOrIgnore(source, real, asDir: true);

        await BackupAsync(source + Path.DirectorySeparatorChar);
        File.Delete(Path.Combine(real, "docs", "job.txt"));

        var problems = await RestoreToOriginalLocationAsync(new(TestOptions) { ["restore-legacy"] = legacyRestore.ToString() }, null);

        Assert.That(problems, Is.Empty);
        Assert.That(File.ReadAllText(Path.Combine(real, "docs", "job.txt")), Is.EqualTo("from the backup"));
        Assert.That(systemIO.IsSymlink(source), Is.True, "the link was replaced");
    }
}
