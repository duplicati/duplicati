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
using System.IO;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Utility;
using Duplicati.Server;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The database of a temporary backup is created some time after its path is chosen. The path is
/// in a folder that only the user running the server can access, so nobody else can put a link
/// where the database is going to be created.
/// </summary>
public class TemporaryBackupDatabaseTests
{
    [Test]
    [Category("Targeted")]
    public void TheDatabaseHasAFolderOfItsOwnThatOnlyTheOwnerCanAccess()
    {
        var path = TemporaryBackupDatabase.CreatePath();
        var folder = Path.GetDirectoryName(path)!;
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(path), Is.False, "the database is created when the backup is first used");
                Assert.That(Directory.Exists(folder), Is.True);
                Assert.That(Path.GetFullPath(Path.GetDirectoryName(folder)!), Is.EqualTo(Path.GetFullPath(TempFolder.SystemTempPath).TrimEnd(Path.DirectorySeparatorChar)));
                Assert.That(SystemIO.IO_OS.DirectoryHasPermissionUserRWOnly(new PathString(folder), false, out var detail), Is.True, detail);
                Assert.That(TemporaryBackupDatabase.CreatePath(), Is.Not.EqualTo(path));
            });
        }
        finally
        {
            TemporaryBackupDatabase.DeleteFolder(path);
        }

        Assert.That(Directory.Exists(folder), Is.False, "the folder is deleted with the temporary backup");
    }

    [Test]
    [Category("Targeted")]
    public void TheFolderIsDeletedWithTheFilesNextToTheDatabase()
    {
        var path = TemporaryBackupDatabase.CreatePath();
        var folder = Path.GetDirectoryName(path)!;
        File.WriteAllText(path, "database");
        File.WriteAllText(path + "-journal", "journal");
        File.WriteAllText(Path.ChangeExtension(path, "backup"), "copy made by a repair");

        TemporaryBackupDatabase.DeleteFolder(path);

        Assert.That(Directory.Exists(folder), Is.False);
    }

    [Test]
    [Category("Targeted")]
    public void ADatabaseThatIsNotInSuchAFolderIsLeftAlone()
    {
        using var other = new TempFolder();
        var made = TemporaryBackupDatabase.CreatePath();
        TemporaryBackupDatabase.DeleteFolder(made);
        var named = Path.Combine(other!, Path.GetFileName(made));
        var elsewhere = Path.Combine(other!, "database.sqlite");
        File.WriteAllText(named, "database");
        File.WriteAllText(elsewhere, "database");

        TemporaryBackupDatabase.DeleteFolder(named);
        TemporaryBackupDatabase.DeleteFolder(elsewhere);
        TemporaryBackupDatabase.DeleteFolder(null);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(named), Is.True, "a folder that was not made for a temporary database is not deleted");
            Assert.That(File.Exists(elsewhere), Is.True);
        });
    }

    [Test]
    [Category("Targeted")]
    [Platform(Exclude = "Win")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void AFolderThatOthersCanAccessIsLeftAlone()
    {
        // Anyone can make a folder with such a name in a shared temporary folder
        var path = TemporaryBackupDatabase.CreatePath();
        var folder = Path.GetDirectoryName(path)!;
        try
        {
            File.WriteAllText(path, "database");
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);

            TemporaryBackupDatabase.DeleteFolder(path);
            Assert.That(File.Exists(path), Is.True);
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            TemporaryBackupDatabase.DeleteFolder(path);
        }

        Assert.That(Directory.Exists(folder), Is.False);
    }

    [Test]
    [Category("Targeted")]
    public void AnOldFolderIsRemovedWithTheOldTemporaryFiles()
    {
        var old = TemporaryBackupDatabase.CreatePath();
        var current = TemporaryBackupDatabase.CreatePath();
        try
        {
            File.WriteAllText(old, "database");
            File.WriteAllText(current, "database");
            var longAgo = DateTime.UtcNow.AddDays(-60);
            File.SetLastWriteTimeUtc(old, longAgo);
            Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(old)!, longAgo);
            // The folder is as old as its newest file
            Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(current)!, longAgo);

            TempFile.RemoveOldApplicationTempFiles((path, ex) => Assert.Fail($"{path}: {ex.Message}"));

            Assert.Multiple(() =>
            {
                Assert.That(Directory.Exists(Path.GetDirectoryName(old)), Is.False);
                Assert.That(File.Exists(current), Is.True);
            });
        }
        finally
        {
            TemporaryBackupDatabase.DeleteFolder(old);
            TemporaryBackupDatabase.DeleteFolder(current);
        }
    }
}
