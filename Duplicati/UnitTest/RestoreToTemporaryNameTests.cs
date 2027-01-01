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
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A file that is not in the target yet is written under another name until it is complete, so a
/// restore that does not finish it leaves no file that looks restored (#1586)
/// </summary>
public class RestoreToTemporaryNameTests : BasicSetupHelper
{
    private const string Suffix = ".duplicati-restoring";

    private Dictionary<string, string?> Options(Dictionary<string, string?>? extra = null)
    {
        var options = new Dictionary<string, string?>(TestOptions)
        {
            // Small volumes, so the two files are in volumes of their own
            ["dblock-size"] = "100kb",
            ["blocksize"] = "10kb",
            ["restore-path"] = RESTOREFOLDER,
            ["restore-with-local-blocks"] = "false",
            ["no-backend-verification"] = "true",
        };
        foreach (var option in extra ?? [])
            options[option.Key] = option.Value;
        return options;
    }

    private async Task BackUpAsync(params (string Name, int Size, int Seed)[] files)
    {
        foreach (var (name, size, seed) in files)
        {
            var data = new byte[size];
            new Random(seed).NextBytes(data);
            File.WriteAllBytes(Path.Combine(DATAFOLDER, name), data);

            // One backup per file, so each file has volumes of its own
            using var c = new Controller("file://" + TARGETFOLDER, Options(), null);
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        }
    }

    private string[] RestoredNames()
        => Directory.Exists(RESTOREFOLDER)
            ? Directory.GetFiles(RESTOREFOLDER, "*", SearchOption.AllDirectories).Select(Path.GetFileName).OfType<string>().OrderBy(x => x).ToArray()
            : [];

    [Test]
    [Category("Targeted")]
    public async Task ARestoredFileHasItsNameAndNoTemporaryFileIsLeftAsync()
    {
        await BackUpAsync(("a.bin", 250_000, 1));

        using (var c = new Controller("file://" + TARGETFOLDER, Options(), null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));

        Assert.That(RestoredNames(), Is.EqualTo(new[] { "a.bin" }));
        Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, "a.bin")), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, "a.bin"))));
    }

    [Test]
    [Category("Targeted")]
    public async Task AStoppedRestoreLeavesNoFileThatLooksRestoredAsync()
    {
        await BackUpAsync(("first.bin", 250_000, 1), ("second.bin", 250_000, 2));

        // The newest volume holds only data of the second file. Without it, the restore stops
        // while the second file is written.
        var newest = Directory.GetFiles(TARGETFOLDER, "*.dblock.*").OrderBy(File.GetLastWriteTimeUtc).Last();
        var kept = Path.Combine(BASEFOLDER, Path.GetFileName(newest));
        File.Move(newest, kept);

        using (var c = new Controller("file://" + TARGETFOLDER, Options(), null))
            Assert.That(async () => await c.RestoreAsync(["*"]), Throws.Exception);

        Assert.Multiple(() =>
        {
            Assert.That(RestoredNames(), Has.No.Member("second.bin"), "the file that was not finished is not left under its name");
            Assert.That(RestoredNames(), Has.Member("second.bin" + Suffix), "what was written of it has the other name");
        });

        // Once the volume is back, the next restore finishes the file, and nothing is left
        File.Move(kept, newest);
        using (var c = new Controller("file://" + TARGETFOLDER, Options(), null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));

        Assert.That(RestoredNames(), Is.EqualTo(new[] { "first.bin", "second.bin" }));
        Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, "second.bin")), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, "second.bin"))));
    }

    [Test]
    [Category("Targeted")]
    public async Task AStoppedRestoreBesideAnotherFileLeavesNoFileThatLooksRestoredAsync()
    {
        await BackUpAsync(("first.bin", 250_000, 1), ("second.bin", 250_000, 2));

        // Another file is where the second file goes, so it is restored under a new name beside it
        Directory.CreateDirectory(RESTOREFOLDER);
        var other = new byte[1000];
        new Random(3).NextBytes(other);
        File.WriteAllBytes(Path.Combine(RESTOREFOLDER, "second.bin"), other);

        var newest = Directory.GetFiles(TARGETFOLDER, "*.dblock.*").OrderBy(File.GetLastWriteTimeUtc).Last();
        File.Move(newest, Path.Combine(BASEFOLDER, Path.GetFileName(newest)));

        using (var c = new Controller("file://" + TARGETFOLDER, Options(), null))
            Assert.That(async () => await c.RestoreAsync(["*"]), Throws.Exception);

        Assert.Multiple(() =>
        {
            Assert.That(RestoredNames().Where(x => x.StartsWith("second", StringComparison.Ordinal) && !x.EndsWith(Suffix, StringComparison.Ordinal)), Is.EqualTo(new[] { "second.bin" }), "the file that was not finished is not left under its new name");
            Assert.That(RestoredNames().Count(x => x.StartsWith("second", StringComparison.Ordinal) && x.EndsWith(Suffix, StringComparison.Ordinal)), Is.EqualTo(1), "what was written of it has the other name");
            Assert.That(File.ReadAllBytes(Path.Combine(RESTOREFOLDER, "second.bin")), Is.EqualTo(other), "the file that was there is kept");
        });
    }

    [Test]
    [Category("Targeted")]
    public async Task AFileUnderItsOtherNameIsLimitedToItsOwnerAsync()
    {
        FilePermissionHelper.LetOthersReadNewFiles(RESTOREFOLDER);
        await BackUpAsync(("first.bin", 250_000, 1), ("second.bin", 250_000, 2));

        var newest = Directory.GetFiles(TARGETFOLDER, "*.dblock.*").OrderBy(File.GetLastWriteTimeUtc).Last();
        var kept = Path.Combine(BASEFOLDER, Path.GetFileName(newest));
        File.Move(newest, kept);

        using (var c = new Controller("file://" + TARGETFOLDER, Options(), null))
            Assert.That(async () => await c.RestoreAsync(["*"]), Throws.Exception);

        // The data is there before the file has its permissions, so what a stopped restore
        // leaves is not readable by others
        var leftover = Path.Combine(RESTOREFOLDER, "second.bin" + Suffix);
        Assert.That(FilePermissionHelper.IsLimitedToOwner(leftover), Is.True, FilePermissionHelper.DescribeAccess(leftover));

        // A file left by a version that did not limit it is limited when it is written again
        var leftoverData = File.ReadAllBytes(leftover);
        File.Delete(leftover);
        File.WriteAllBytes(leftover, leftoverData);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(leftover, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        Assert.That(FilePermissionHelper.IsLimitedToOwner(leftover), Is.False, "the test file is open to others");

        using (var c = new Controller("file://" + TARGETFOLDER, Options(), null))
            Assert.That(async () => await c.RestoreAsync(["*"]), Throws.Exception);
        Assert.That(FilePermissionHelper.IsLimitedToOwner(leftover), Is.True, FilePermissionHelper.DescribeAccess(leftover));

        // Without --restore-permissions the finished files have the permissions of a new file, as before
        File.Move(kept, newest);
        using (var c = new Controller("file://" + TARGETFOLDER, Options(), null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));

        var expected = FilePermissionHelper.DescribeNewFileAccess(RESTOREFOLDER);
        Assert.Multiple(() =>
        {
            Assert.That(RestoredNames(), Is.EqualTo(new[] { "first.bin", "second.bin" }));
            Assert.That(FilePermissionHelper.DescribeAccess(Path.Combine(RESTOREFOLDER, "first.bin")), Is.EqualTo(expected));
            Assert.That(FilePermissionHelper.DescribeAccess(Path.Combine(RESTOREFOLDER, "second.bin")), Is.EqualTo(expected));
        });
    }

    /// <summary>
    /// Gives a source file permissions of its own, which differ from those of a new file
    /// </summary>
    private static void SetOwnPermissions(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new FileInfo(path);
            var security = info.GetAccessControl();
            security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.AuthenticatedUserSid, null),
                System.Security.AccessControl.FileSystemRights.Read,
                System.Security.AccessControl.AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        else
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
    }

    [Test]
    [Category("Targeted")]
    public async Task ARestoredFileGetsThePermissionsItIsToHaveAsync([Values] bool restorePermissions)
    {
        FilePermissionHelper.LetOthersReadNewFiles(RESTOREFOLDER);
        var own = Path.Combine(DATAFOLDER, "own.bin");
        var readOnly = Path.Combine(DATAFOLDER, "readonly.bin");
        foreach (var (path, seed) in new[] { (own, 1), (readOnly, 2) })
        {
            var data = new byte[50_000];
            new Random(seed).NextBytes(data);
            File.WriteAllBytes(path, data);
        }
        SetOwnPermissions(own);
        File.SetAttributes(readOnly, File.GetAttributes(readOnly) | FileAttributes.ReadOnly);

        var restoredOwn = Path.Combine(RESTOREFOLDER, "own.bin");
        var restoredReadOnly = Path.Combine(RESTOREFOLDER, "readonly.bin");
        try
        {
            using (var c = new Controller("file://" + TARGETFOLDER, Options(), null))
                TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

            var extra = new Dictionary<string, string> { ["restore-permissions"] = restorePermissions.ToString() };
            using (var c = new Controller("file://" + TARGETFOLDER, Options(extra), null))
                TestUtils.AssertResults(await c.RestoreAsync(["*"]));

            // Without the permissions from the backup, a file has those of a new file. The
            // read-only attribute is restored either way, and is a permission outside Windows.
            var newFile = FilePermissionHelper.DescribeNewFileAccess(RESTOREFOLDER);
            Assert.Multiple(() =>
            {
                Assert.That(FilePermissionHelper.DescribeAccess(restoredOwn), restorePermissions ? Is.EqualTo(FilePermissionHelper.DescribeAccess(own)) : Is.EqualTo(newFile));
                Assert.That(FilePermissionHelper.DescribeAccess(own), Is.Not.EqualTo(newFile), "the source file has permissions of its own");
                Assert.That(File.GetAttributes(restoredReadOnly).HasFlag(FileAttributes.ReadOnly), Is.True);
                Assert.That(FilePermissionHelper.IsLimitedToOwner(restoredReadOnly), Is.False, FilePermissionHelper.DescribeAccess(restoredReadOnly));
                if (!OperatingSystem.IsWindows() && !restorePermissions)
                    Assert.That(File.GetUnixFileMode(restoredReadOnly), Is.EqualTo(File.GetUnixFileMode(readOnly)));
            });
        }
        finally
        {
            // A read-only file cannot be deleted on Windows when the folders are cleaned up
            foreach (var path in new[] { readOnly, restoredReadOnly }.Where(File.Exists))
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task AFileWhosePermissionsCannotBeRestoredGetsThoseOfANewFileAsync()
    {
        if (Environment.IsPrivilegedProcess && !OperatingSystem.IsWindows())
            Assert.Ignore("The owner of a file can be set by root, so the permissions do not fail to apply");

        FilePermissionHelper.LetOthersReadNewFiles(RESTOREFOLDER);
        var path = Path.Combine(RESTOREFOLDER, "file.bin");

        // Rules that cannot be read, and an owner that only root can give a file
        var metadata = OperatingSystem.IsWindows()
            ? new Dictionary<string, string?> { ["win-ext:accessrules"] = "not the rules" }
            : new Dictionary<string, string?> { ["unix:uid-gid-perm"] = "0-0-384" };

        using var provider = new Duplicati.Library.SourceProvider.FileRestoreDestinationProvider(RESTOREFOLDER, false, false, true);
        await using (var stream = await provider.OpenTemporaryFile(path + Suffix, default))
            stream.Write([1, 2, 3]);
        await provider.RenameFile(path + Suffix, path, default);
        Assert.That(FilePermissionHelper.IsLimitedToOwner(path), Is.True, FilePermissionHelper.DescribeAccess(path));

        Assert.That(async () => await provider.WriteMetadata(path, metadata, false, true, false, default), Throws.Exception);
        Assert.That(FilePermissionHelper.IsLimitedToOwner(path), Is.True, "the file is limited until the restore gives up on its permissions");

        await provider.ApplyDefaultPermissions(path, default);
        Assert.That(FilePermissionHelper.DescribeAccess(path), Is.EqualTo(FilePermissionHelper.DescribeNewFileAccess(RESTOREFOLDER)));
    }

    [Test]
    [Category("Targeted")]
    public void ANameAtTheLimitGetsAShorterNameThatStaysTheSame()
    {
        var folder = Path.Combine(RESTOREFOLDER, "sub") + Path.DirectorySeparatorChar;
        var longName = new string('y', 255);
        var otherLongName = new string('y', 250) + "zzzzz";

        var path = Duplicati.Library.Main.Operation.Restore.FileProcessor.GetRestoringPath(folder + longName);
        var name = Path.GetFileName(path);

        Assert.Multiple(() =>
        {
            Assert.That(Path.GetDirectoryName(path) + Path.DirectorySeparatorChar, Is.EqualTo(folder), "in the same folder");
            Assert.That(name, Does.EndWith(Suffix));
            Assert.That(name.Length, Is.LessThanOrEqualTo(255));
            Assert.That(Duplicati.Library.Main.Operation.Restore.FileProcessor.GetRestoringPath(folder + longName), Is.EqualTo(path), "the same each time");
            Assert.That(Duplicati.Library.Main.Operation.Restore.FileProcessor.GetRestoringPath(folder + otherLongName), Is.Not.EqualTo(path), "another long name that starts alike");
            Assert.That(Duplicati.Library.Main.Operation.Restore.FileProcessor.GetRestoringPath(folder + "a.bin"), Is.EqualTo(folder + "a.bin" + Suffix), "a short name is kept");
        });

        // A name of characters that take more than one byte in UTF-8 is shortened by bytes where they count
        var wide = Duplicati.Library.Main.Operation.Restore.FileProcessor.GetRestoringPath(folder + new string('あ', 100));
        Assert.That(OperatingSystem.IsWindows() ? Path.GetFileName(wide).Length : System.Text.Encoding.UTF8.GetByteCount(Path.GetFileName(wide)), Is.LessThanOrEqualTo(255));
    }

    [Test]
    [Category("Targeted")]
    public async Task AFileInTheTargetIsPatchedInPlaceAsync()
    {
        await BackUpAsync(("a.bin", 250_000, 1));
        Directory.CreateDirectory(RESTOREFOLDER);
        var target = Path.Combine(RESTOREFOLDER, "a.bin");
        var changed = File.ReadAllBytes(Path.Combine(DATAFOLDER, "a.bin"));
        changed[100] ^= 0xff;
        File.WriteAllBytes(target, changed);

        using (var c = new Controller("file://" + TARGETFOLDER, Options(new() { ["overwrite"] = "true" }), null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));

        Assert.That(RestoredNames(), Is.EqualTo(new[] { "a.bin" }));
        Assert.That(File.ReadAllBytes(target), Is.EqualTo(File.ReadAllBytes(Path.Combine(DATAFOLDER, "a.bin"))));
    }
}
