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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// A restore to another folder checks that each path is inside that folder. A folder in the path
/// can be replaced by a link after the check, so what is written is written through a folder
/// that is open and was itself checked.
/// </summary>
public class RestoreSwappedLinkTests : BasicSetupHelper
{
    /// <summary>The folder that is restored to</summary>
    private string Target => Path.Combine(DATAFOLDER, "target");
    /// <summary>A folder next to the restore folder</summary>
    private string Outside => Path.Combine(DATAFOLDER, "outside");

    [SetUp]
    public void MakeFolders()
    {
        Directory.CreateDirectory(Path.Combine(Target, "sub"));
        Directory.CreateDirectory(Outside);
    }

    [TearDown]
    public void RemoveLinks()
    {
        // The recursive delete of the test folders cannot remove a junction
        RemoveLinks(new DirectoryInfo(DATAFOLDER));
    }

    /// <summary>
    /// Removes the links in a folder, without following them
    /// </summary>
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
    private static void MakeFolderLink(string path, string target)
    {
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
    /// Makes a symbolic link to a file, and ignores the test if the user is not allowed to make one
    /// </summary>
    private static void MakeFileLink(string path, string target)
    {
        try
        {
            File.CreateSymbolicLink(path, target);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is (IOException or UnauthorizedAccessException))
        {
            Assert.Ignore($"Symbolic links cannot be made here: {ex.Message}");
        }
    }

    [Test]
    [Category("RestoreHandler")]
    public void AFolderIsOpenedIfItIsInsideWhereverTheLinksLead()
    {
        MakeFolderLink(Path.Combine(Target, "out"), Outside);
        MakeFolderLink(Path.Combine(Target, "in"), Path.Combine(Target, "sub"));
        MakeFolderLink(Path.Combine(DATAFOLDER, "target-link"), Target);

        Assert.Multiple(() =>
        {
            AssertOpens(Target, true, "the folder itself");
            AssertOpens(Path.Combine(Target, "sub"), true, "a folder in it");
            AssertOpens(Path.Combine(Target, "in"), true, "a link to a folder in it");
            AssertOpens(Path.Combine(Target, "sub", "..", "sub"), true, "a path that stays in it");
            AssertOpens(Path.Combine(DATAFOLDER, "target-link", "sub"), true, "a path through a link to it");
            AssertOpens(Path.Combine(Target, "out"), false, "a link that leads out of it");
            AssertOpens(DATAFOLDER, false, "the folder it is in");
            AssertOpens(Outside, false, "a folder next to it");
        });

        using (var folder = ContainedFolder.TryOpen(Path.Combine(Target, "sub"), Path.Combine(DATAFOLDER, "target-link")))
            Assert.That(folder, Is.Not.Null, "the folder to stay inside can be given as a link");

        Assert.That(() => ContainedFolder.TryOpen(Path.Combine(Target, "missing"), Target), Throws.InstanceOf<IOException>());

        void AssertOpens(string path, bool expected, string what)
        {
            using var folder = ContainedFolder.TryOpen(path, Target);
            Assert.That(folder != null, Is.EqualTo(expected), what);
        }
    }

    [Test]
    [Category("RestoreHandler")]
    public void FilesAreOpenedMovedAndDeletedInTheOpenFolder()
    {
        var sub = Path.Combine(Target, "sub");
        var other = Path.Combine(Target, "other");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(sub, "kept.txt"), "what the file held");

        using var folder = ContainedFolder.TryOpen(sub, Target)!;
        using var otherFolder = ContainedFolder.TryOpen(other, Target)!;

        using (var stream = folder.OpenFile("new.txt", FileAccess.Write, false, out _)!)
            stream.Write("new"u8);
        using (var stream = folder.OpenFile("kept.txt", FileAccess.ReadWrite, false, out _)!)
        {
            Assert.That(stream.Length, Is.EqualTo("what the file held".Length), "a file that is opened keeps what it holds");
            stream.Write("WHAT"u8);
        }
        using (var stream = folder.OpenFile("private.txt", FileAccess.ReadWrite, true, out var limitError)!)
            Assert.That(limitError, Is.Null);

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(Path.Combine(sub, "new.txt")), Is.EqualTo("new"));
            Assert.That(File.ReadAllText(Path.Combine(sub, "kept.txt")), Is.EqualTo("WHAT the file held"));
            if (!OperatingSystem.IsWindows())
            {
                Assert.That(File.GetUnixFileMode(Path.Combine(sub, "private.txt")), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
                File.WriteAllText(Path.Combine(other, "plain.txt"), "");
                Assert.That(File.GetUnixFileMode(Path.Combine(sub, "new.txt")), Is.EqualTo(File.GetUnixFileMode(Path.Combine(other, "plain.txt"))), "a new file has the permissions any new file gets");
                File.Delete(Path.Combine(other, "plain.txt"));
            }
        });

        using (new FileStream(Path.Combine(sub, "kept.txt"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.That(() => folder.OpenFile("kept.txt", FileAccess.Write, false, out _), Throws.InstanceOf<IOException>(), "a file that is held open is refused, as it is when opened by path");

        folder.MoveFile("new.txt", folder, "renamed.txt");
        folder.MoveFile("renamed.txt", otherFolder, "moved.txt");
        Assert.That(() => folder.MoveFile("kept.txt", otherFolder, "moved.txt"), Throws.InstanceOf<IOException>(), "a move does not replace a file");
        folder.DeleteFile("kept.txt");
        folder.DeleteFile("kept.txt");

        Assert.Multiple(() =>
        {
            Assert.That(Directory.GetFiles(sub).Select(Path.GetFileName), Is.EquivalentTo(new[] { "private.txt" }));
            Assert.That(File.ReadAllText(Path.Combine(other, "moved.txt")), Is.EqualTo("new"));
            Assert.That(() => folder.OpenFile(Path.Combine("..", "other", "moved.txt"), FileAccess.Write, false, out _), Throws.ArgumentException);
            Assert.That(() => folder.DeleteFile(".."), Throws.ArgumentException);
        });
    }

    [Test]
    [Category("RestoreHandler")]
    public void ALinkToAFileOutsideIsNotWrittenThrough()
    {
        var victim = Path.Combine(Outside, "victim.txt");
        File.WriteAllText(victim, "untouched");
        MakeFileLink(Path.Combine(Target, "sub", "file.txt"), victim);

        using (var folder = ContainedFolder.TryOpen(Path.Combine(Target, "sub"), Target)!)
        using (var stream = folder.OpenFile("file.txt", FileAccess.Write, false, out _))
            Assert.That(stream, Is.Null);

        using var provider = new FileRestoreDestinationProvider(Target, false, false, true);
        Assert.That(async () => await provider.OpenWrite(Path.Combine(Target, "sub", "file.txt"), default), Throws.InstanceOf<UserInformationException>());
        Assert.That(File.ReadAllText(victim), Is.EqualTo("untouched"));
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task ALinkToAFileInsideIsStillWrittenThroughAsync()
    {
        var real = Path.Combine(Target, "real.txt");
        File.WriteAllText(real, "old");
        // A link with a relative target, and a link to that link
        MakeFileLink(Path.Combine(Target, "sub", "file.txt"), Path.Combine("..", "real.txt"));
        MakeFileLink(Path.Combine(Target, "sub", "again.txt"), "file.txt");

        using var provider = new FileRestoreDestinationProvider(Target, false, false, true);
        await using (var stream = await provider.OpenWrite(Path.Combine(Target, "sub", "again.txt"), default))
            stream.Write("NEW"u8);

        Assert.That(File.ReadAllText(real), Is.EqualTo("NEW"));
        Assert.That(new FileInfo(Path.Combine(Target, "sub", "file.txt")).LinkTarget, Is.Not.Null, "the link is left as it is");
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task ARestoreWithoutTheLimitStillFollowsLinksOutAsync()
    {
        MakeFolderLink(Path.Combine(Target, "out"), Outside);

        using var provider = new FileRestoreDestinationProvider(Target, true, false, true);
        var path = Path.Combine(Target, "out", "file.txt");
        await using (var stream = await provider.OpenWrite(path, default))
            stream.Write("data"u8);
        await provider.RenameFile(path, Path.Combine(Target, "out", "renamed.txt"), default);

        Assert.That(File.ReadAllText(Path.Combine(Outside, "renamed.txt")), Is.EqualTo("data"));
        await provider.DeleteFile(Path.Combine(Target, "out", "renamed.txt"), default);
        Assert.That(Directory.GetFiles(Outside), Is.Empty);
    }

    /// <summary>
    /// On Windows the entries are reached by path, and the open folder is what keeps the path from changing
    /// </summary>
    [Test]
    [Category("RestoreHandler")]
    [Platform("Win")]
    public void AFolderAboveAnOpenFolderCannotBeReplacedOnWindows()
    {
        var deep = Path.Combine(Target, "sub", "deep");
        Directory.CreateDirectory(deep);

        using (ContainedFolder.TryOpen(deep, Target))
            Assert.Multiple(() =>
            {
                Assert.That(() => Directory.Move(Path.Combine(Target, "sub"), Path.Combine(Target, "parked")), Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
                Assert.That(() => Directory.Move(deep, Path.Combine(Target, "parked")), Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
            });

        Directory.Move(Path.Combine(Target, "sub"), Path.Combine(Target, "parked"));
    }

    /// <summary>
    /// A folder in the path is replaced by a link to another folder, over and over, while files
    /// are written, renamed and deleted through the path. Nothing may happen in the other folder.
    /// </summary>
    [Test]
    [Category("RestoreHandler")]
    [Platform(Exclude = "Win", Reason = "A junction is made by a separate process, which is too slow to hit the moment")]
    public async Task AFolderThatIsSwappedForALinkDoesNotLeadWritesOutAsync()
    {
        var sub = Path.Combine(Target, "sub");
        var parked = Path.Combine(Target, "parked");
        File.WriteAllText(Path.Combine(Outside, "victim.txt"), "untouched");
        File.WriteAllText(Path.Combine(Outside, "source.txt"), "untouched");

        using var provider = new FileRestoreDestinationProvider(Target, false, false, true);
        var stop = 0;
        var swaps = 0L;
        var swapper = Task.Run(() =>
        {
            while (Volatile.Read(ref stop) == 0)
            {
                Directory.Move(sub, parked);
                Directory.CreateSymbolicLink(sub, Outside);
                Thread.Yield();
                File.Delete(sub);
                Directory.Move(parked, sub);
                Interlocked.Increment(ref swaps);
            }
        });

        var attempts = 0;
        try
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < TimeSpan.FromSeconds(4) && !swapper.IsCompleted)
            {
                attempts++;
                await Try(async () => { await using var s = await provider.OpenWrite(Path.Combine(sub, "written.txt"), default); s.WriteByte(1); });
                await Try(async () => { await using var s = await provider.OpenReadWrite(Path.Combine(sub, "victim.txt"), default); s.WriteByte(1); });
                await Try(async () => { await using var s = await provider.OpenTemporaryFile(Path.Combine(sub, "temporary.txt"), default); s.WriteByte(1); });
                await Try(() => provider.RenameFile(Path.Combine(sub, "source.txt"), Path.Combine(sub, "renamed.txt"), default));
                await Try(() => provider.DeleteFile(Path.Combine(sub, "victim.txt"), default));
            }
        }
        finally
        {
            Volatile.Write(ref stop, 1);
            await swapper;
        }

        Assert.That(Interlocked.Read(ref swaps), Is.GreaterThan(100), "the folder was swapped while the files were written");
        Assert.That(attempts, Is.GreaterThan(100));
        Assert.Multiple(() =>
        {
            Assert.That(Directory.GetFiles(Outside).Select(Path.GetFileName), Is.EquivalentTo(new[] { "victim.txt", "source.txt" }));
            Assert.That(File.ReadAllText(Path.Combine(Outside, "victim.txt")), Is.EqualTo("untouched"));
            Assert.That(File.ReadAllText(Path.Combine(Outside, "source.txt")), Is.EqualTo("untouched"));
            Assert.That(File.Exists(Path.Combine(sub, "written.txt")), Is.True, "the files are written when the folder is in place");
        });

        // Most attempts are refused, as the path leads out half of the time
        static async Task Try(Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UserInformationException)
            {
            }
        }
    }
}
