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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Main;
using Duplicati.Library.SourceProvider;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests restoring to another folder when there are links in that folder, or in the backup.
/// </summary>
public class RestorePathLinkTests : BasicSetupHelper
{
    /// <summary>The folder that is backed up</summary>
    private string Source => Path.Combine(DATAFOLDER, "source");
    /// <summary>A folder next to the restore folder</summary>
    private string Outside => Path.Combine(DATAFOLDER, "outside");

    [TearDown]
    public void RemoveLinks()
    {
        // The recursive delete of the test folders cannot remove a junction
        foreach (var root in new[] { RESTOREFOLDER, DATAFOLDER })
            RemoveLinks(new DirectoryInfo(root));
    }

    /// <summary>
    /// Removes the links in a folder, without following them
    /// </summary>
    /// <param name="folder">The folder, which is removed if it is a link</param>
    private static void RemoveLinks(DirectoryInfo folder)
    {
        if (folder.LinkTarget != null)
            folder.Delete();
        else if (folder.Exists)
            foreach (var entry in folder.GetDirectories())
                RemoveLinks(entry);
    }

    /// <summary>
    /// Makes a link to a folder, which on Windows is a junction, as that needs no privilege
    /// </summary>
    /// <param name="path">Where to make it</param>
    /// <param name="target">The full path it points to</param>
    private static void MakeFolderLink(string path, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (OperatingSystem.IsWindows())
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{path}\" \"{target}\"") { UseShellExecute = false, RedirectStandardOutput = true })!;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
        }
        else
            Directory.CreateSymbolicLink(path, target);

        Assert.That(new DirectoryInfo(path).LinkTarget, Is.Not.Null, "the test could not make a link");
    }

    /// <summary>
    /// Makes a symbolic link to a folder, and ignores the test if the user is not allowed to make one
    /// </summary>
    /// <param name="path">Where to make it</param>
    /// <param name="target">The target, as it is written to the link</param>
    private static void MakeSymbolicLink(string path, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            Directory.CreateSymbolicLink(path, target);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is (IOException or UnauthorizedAccessException))
        {
            Assert.Ignore($"Symbolic links cannot be made here: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes a file, and makes the folder it is in
    /// </summary>
    /// <param name="path">The path of the file</param>
    /// <param name="content">The content</param>
    private static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    /// <summary>
    /// Backs up the source folder
    /// </summary>
    private async Task BackupAsync()
    {
        using var c = new Controller("file://" + TARGETFOLDER, new Dictionary<string, string?>(TestOptions), null);
        var results = await c.BackupAsync([Source]);
        Assert.That(results.Errors, Is.Empty);
    }

    /// <summary>
    /// Restores everything to the restore folder. Entries that are not restored are reported as errors or warnings.
    /// </summary>
    /// <param name="legacy">Whether to use the legacy restore engine</param>
    /// <param name="overwrite">Whether existing files are replaced</param>
    /// <param name="version">The version to restore</param>
    /// <returns>The errors and warnings</returns>
    private async Task<string[]> RestoreAsync(bool legacy, bool overwrite = true, int version = 0)
    {
        var options = new Dictionary<string, string?>(TestOptions)
        {
            ["restore-path"] = RESTOREFOLDER,
            ["restore-legacy"] = legacy.ToString(),
            ["overwrite"] = overwrite.ToString(),
            ["version"] = version.ToString(),
#if DEBUG
            // In unittest mode an entry that is not restored is thrown rather than reported
            ["unittest-mode"] = "false"
#endif
        };

        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.RestoreAsync(null);
        return [.. results.Errors, .. results.Warnings];
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task RestoreWithAFolderBelowALinkInTheTargetAsync([Values] bool legacy, [Values] bool overwrite, [Values] bool fileExists)
    {
        Write(Path.Combine(Source, "link", "sub", "file.txt"), "from backup");
        Write(Path.Combine(Source, "other.txt"), "other");
        await BackupAsync();

        // The folder below the link exists, and is not a link itself
        var existing = Path.Combine(Outside, "sub", "file.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(existing)!);
        if (fileExists)
            File.WriteAllText(existing, "outside");
        MakeFolderLink(Path.Combine(RESTOREFOLDER, "link"), Outside);

        var messages = await RestoreAsync(legacy, overwrite);

        Assert.That(Directory.GetFiles(Outside, "*", SearchOption.AllDirectories), Is.EqualTo(fileExists ? new[] { existing } : []));
        if (fileExists)
            Assert.That(File.ReadAllText(existing), Is.EqualTo("outside"));
        Assert.That(messages, Has.Some.Contains("Path traversal detected"));
        Assert.That(File.ReadAllText(Path.Combine(RESTOREFOLDER, "other.txt")), Is.EqualTo("other"), "the other files should be restored");
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task ALinkThatStaysInTheTargetIsFollowedAsync([Values] bool legacy)
    {
        Write(Path.Combine(Source, "link", "sub", "file.txt"), "from backup");
        Write(Path.Combine(Source, "other.txt"), "other");
        await BackupAsync();

        Directory.CreateDirectory(Path.Combine(RESTOREFOLDER, "real", "sub"));
        MakeFolderLink(Path.Combine(RESTOREFOLDER, "link"), Path.Combine(RESTOREFOLDER, "real"));

        var messages = await RestoreAsync(legacy);

        Assert.That(messages, Is.Empty);
        Assert.That(File.ReadAllText(Path.Combine(RESTOREFOLDER, "real", "sub", "file.txt")), Is.EqualTo("from backup"));
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task ATargetThatIsALinkCanBeRestoredToAsync([Values] bool legacy)
    {
        Write(Path.Combine(Source, "folder", "file.txt"), "from backup");
        Write(Path.Combine(Source, "..data", "file.txt"), "dots");
        await BackupAsync();

        Directory.CreateDirectory(Outside);
        if (Directory.Exists(RESTOREFOLDER))
            Directory.Delete(RESTOREFOLDER, true);
        MakeFolderLink(RESTOREFOLDER, Outside);

        var messages = await RestoreAsync(legacy);

        Assert.That(messages, Is.Empty);
        Assert.That(File.ReadAllText(Path.Combine(Outside, "folder", "file.txt")), Is.EqualTo("from backup"));
        Assert.That(File.ReadAllText(Path.Combine(Outside, "..data", "file.txt")), Is.EqualTo("dots"), "a name that starts with two dots is inside the target");
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task RestoreRelativeLinksAsync([Values] bool legacy, [Values("a", "z")] string folder)
    {
        // The second link has a target that goes through the first. The name of the folder decides
        // which link is restored first.
        MakeSymbolicLink(Path.Combine(Source, folder, "up"), "..");
        var link = Path.Combine(Source, "m");
        MakeSymbolicLink(link, Path.Combine(folder, "up", "..", Path.GetFileName(DATAFOLDER), "outside"));
        Write(Path.Combine(Source, "other.txt"), "other");
        await BackupAsync();

        // The next version has a folder in place of the link
        if (OperatingSystem.IsWindows())
            Directory.Delete(link);
        else
            File.Delete(link);
        Write(Path.Combine(link, "sub", "file.txt"), "from backup");
        await Task.Delay(1100);
        await BackupAsync();

        Directory.CreateDirectory(Path.Combine(Outside, "sub"));
        await RestoreAsync(legacy, version: 1);
        Assert.That(new DirectoryInfo(Path.Combine(RESTOREFOLDER, "m")).LinkTarget, Is.Null, "a link with a parent segment after a name should be skipped");
        Assert.That(new DirectoryInfo(Path.Combine(RESTOREFOLDER, folder, "up")).LinkTarget, Is.EqualTo(".."), "the other link should be restored");

        await RestoreAsync(legacy, version: 0);
        Assert.That(Directory.GetFiles(Outside, "*", SearchOption.AllDirectories), Is.Empty);
        Assert.That(File.ReadAllText(Path.Combine(RESTOREFOLDER, "m", "sub", "file.txt")), Is.EqualTo("from backup"));
    }

    [Test]
    public async Task ALinkIsCheckedFromTheFolderItEndsUpInAsync()
    {
        // The parent of the new link leads to the target itself, which is one level above what the text says
        var target = Path.Combine(DATAFOLDER, "target");
        Directory.CreateDirectory(target);
        MakeFolderLink(Path.Combine(target, "a", "up"), target);

        using var provider = new FileRestoreDestinationProvider(target, false, false, true);
        var link = Path.Combine(target, "a", "up", "link");
        var made = await provider.WriteMetadata(link, new Dictionary<string, string?> { ["CoreSymlinkTarget"] = Path.Combine("..", "outside") }, false, false, false, default);

        Assert.That(made, Is.False);
        Assert.That(new DirectoryInfo(link).LinkTarget, Is.Null);
    }

    [Test]
    public void LinksThatPointAtEachOtherAreNotInside()
    {
        var target = Path.Combine(DATAFOLDER, "target");
        var a = Path.Combine(target, "a");
        var b = Path.Combine(target, "b");
        Directory.CreateDirectory(b);
        MakeFolderLink(a, b);
        Directory.Delete(b);
        MakeFolderLink(b, a);

        Assert.That(Util.IsPathInsideTarget(Path.Combine(a, "file.txt"), target), Is.False);
    }

    [Test]
    public void ALinkToAMissingFolderIsResolved()
    {
        var target = Path.Combine(DATAFOLDER, "target");
        Directory.CreateDirectory(Outside);
        MakeFolderLink(Path.Combine(target, "link"), Outside);
        Directory.Delete(Outside);

        Assert.That(Util.IsPathInsideTarget(Path.Combine(target, "link", "file.txt"), target), Is.False);
    }

    [Test]
    public void TheCasingOfTheTargetMattersWhereFilenamesAreCaseSensitive()
    {
        var target = Path.Combine(DATAFOLDER, "target");
        Assert.That(Util.IsPathInsideTarget(Path.Combine(DATAFOLDER, "TARGET"), target), Is.EqualTo(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()));
    }
}
