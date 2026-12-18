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
using System.Linq;
using Duplicati.Server;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A server that runs as a service offers the home folders of the users of the computer,
/// as its own home folder is that of the service account (#1739)
/// </summary>
[TestFixture]
public class UserHomeFoldersTests
{
    [Test]
    public void TheWindowsProfilesOfPeopleAreUsed()
    {
        var homes = UserHomeFolders.FromWindowsProfiles([
            ("S-1-5-18", @"C:\WINDOWS\system32\config\systemprofile"),
            ("S-1-5-19", @"C:\WINDOWS\ServiceProfiles\LocalService"),
            ("S-1-5-80-3880006512-4290199581", @"C:\WINDOWS\ServiceProfiles\MSSQL$SQLEXPRESS"),
            ("S-1-5-21-1-2-3-1003", @"C:\Users\bob smith"),
            ("S-1-5-21-1-2-3-1001", @"D:\Profiles\Alice\"),
            // The copy Windows keeps of a profile it failed to load
            ("S-1-5-21-1-2-3-1001.bak", @"D:\Profiles\Alice"),
            ("S-1-12-1-4-5-6-7", @"C:\Users\CarolEntra"),
            ("S-1-5-21-1-2-3-1004", null),
            ("S-1-5-21-1-2-3-1005", @"C:\Users\100%"),
        ]).ToList();

        Assert.That(homes, Is.EqualTo(new[] {
            new UserHomeFolders.UserHome("Alice", @"D:\Profiles\Alice"),
            new UserHomeFolders.UserHome("bob smith", @"C:\Users\bob smith"),
            new UserHomeFolders.UserHome("CarolEntra", @"C:\Users\CarolEntra"),
        }));
    }

    [Test]
    public void TheRegularUsersOfAPasswdFileAreUsed()
    {
        var homes = UserHomeFolders.FromPasswd([
            "root:x:0:0:root:/root:/bin/bash",
            "www-data:x:33:33:www-data:/var/www:/usr/sbin/nologin",
            "nobody:x:65534:65534:nobody:/nonexistent:/usr/sbin/nologin",
            "bob:x:1001:1001:Bob,,,:/srv/homes/bob:/bin/bash",
            "alice:x:1000:1000::/home/alice:/bin/zsh",
            "nohome:x:1002:1002::/:/bin/sh",
            "# a comment",
            "",
        ]).ToList();

        Assert.That(homes, Is.EqualTo(new[] {
            new UserHomeFolders.UserHome("alice", "/home/alice"),
            new UserHomeFolders.UserHome("bob", "/srv/homes/bob"),
        }));
    }

    [Test]
    public void TheHomeFoldersOfMacOSAreUsed()
    {
        var root = Path.Combine(Path.GetTempPath(), $"duplicati-user-homes-{Guid.NewGuid()}");
        try
        {
            foreach (var name in new[] { "bob", "alice", "Shared", ".hidden" })
                Directory.CreateDirectory(Path.Combine(root, name));
            File.WriteAllText(Path.Combine(root, "file"), "");

            Assert.That(UserHomeFolders.FromMacOSUsersFolder(root), Is.EqualTo(new[] {
                new UserHomeFolders.UserHome("alice", Path.Combine(root, "alice")),
                new UserHomeFolders.UserHome("bob", Path.Combine(root, "bob")),
            }));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    /// <summary>
    /// The home folders are only offered to a service, but a source that uses one is found by any server
    /// </summary>
    [Test]
    public void TheHomeFoldersOfThisComputerAreKnown()
    {
        var homes = UserHomeFolders.Enumerate().Where(x => Directory.Exists(x.Path)).ToList();
        if (homes.Count == 0 || QnapSharedFolders.IsQnapPackage)
            Assert.Ignore("This computer has no home folders to look for");

        var listed = SpecialFolders.ListedNodes.Select(x => x.id).ToHashSet();
        foreach (var home in homes)
        {
            var token = UserHomeFolders.TokenFor(home.Name);
            Assert.That(SpecialFolders.ExpandEnvironmentVariables(token + Path.DirectorySeparatorChar + "x"), Is.EqualTo(home.Path + Path.DirectorySeparatorChar + "x"));
            Assert.That(SpecialFolders.TranslateToDisplayString(token), Is.EqualTo($"Home ({home.Name})"));
            Assert.That(listed.Contains(token), Is.EqualTo(UserHomeFolders.RunsAsSystemAccount()));
        }
    }
}
